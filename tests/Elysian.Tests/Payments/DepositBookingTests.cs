using System.Reflection;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Booking.Commands;
using Elysian.Application.Features.Booking.Models;
using Elysian.Application.Features.Booking.Queries;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Platform;
using Elysian.Application.Features.Platform.Commands;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Elysian.Tests.Payments
{
    /// <summary>
    /// A deposit paid to book, end to end against a fake Stripe and a fake calendar
    /// </summary>
    public partial class DepositBookingTests : IDisposable
    {
        private const string Slug = "family";
        private const string Site = "www.example.com";
        private static readonly TimeZoneInfo Eastern = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

        private readonly TestHost host = new();
        private readonly FakePaymentGateway gateway = new() { Status = new PaymentAccountStatus(true, false) };
        private readonly FakeCalendar calendar = new();
        private readonly List<OutgoingEmail> sent = [];
        private readonly Mock<IEmailService> email = new();
        private readonly Mock<IHumanVerificationService> human = new();
        private readonly MutableClock clock = new(DateTimeOffset.UtcNow);
        private readonly MemoryCache cache = new(new MemoryCacheOptions());
        private readonly BookingSettings booking = new() { DepositMode = BookingDepositModes.Required, DepositCents = 10000 };
        private readonly StripeSettings stripe = new() { SecretKey = "sk_test_placeholder", AdminAppUrl = "https://manage.example.com", Tenants = "test", SandboxAccountId = FakePaymentGateway.PracticeAccount };

        /// <summary>The platform's sandbox, where test payments are made. Null: this platform has none set up.</summary>
        private FakePaymentGateway? sandbox = FakePaymentGateway.Sandbox();

        /// <summary>The site as the request sees it: live for payments unless a test puts it in sandbox</summary>
        private Finbuckle.MultiTenant.Abstractions.IMultiTenantContextAccessor<ElysianTenantInfo>? asSite;
        private Finbuckle.MultiTenant.Abstractions.IMultiTenantContextAccessor<ElysianTenantInfo> SiteNow => asSite ?? host.TenantAccessor;

        /// <summary>Ten days out at 8:00 in the morning, the photographer's time: a time the default rules offer</summary>
        private readonly DateTimeOffset start;

        public DepositBookingTests()
        {
            var day = TimeZoneInfo.ConvertTime(clock.Now, Eastern).Date.AddDays(10).AddHours(8);
            start = new DateTimeOffset(day, Eastern.GetUtcOffset(day));

            email.Setup(e => e.SendAsync(It.IsAny<OutgoingEmail>(), It.IsAny<CancellationToken>()))
                .Callback<OutgoingEmail, CancellationToken>((message, _) => sent.Add(message))
                .ReturnsAsync((string?)null);
            human.Setup(h => h.VerifyAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

            host.Context.Products.Add(new Product
            {
                ProductId = 7, SerialNumber = Slug, Name = "Family Session", Description = "An hour together", Grade = "", Code = "", Sku = "",
                LookupCode = "", Price = 450m, ProductTypeId = (int)ProductTypes.Session, PriceTypeId = (int)PriceTypes.Fixed,
            });
            host.Context.ProductSessions.Add(new ProductSession { ProductId = 7, DurationMinutes = 60, Collection = "Portraits", Location = "Riverside Park" });
            host.Context.PaymentAccounts.Add(new PaymentAccount { StripeAccountId = "acct_1", CanTakePayments = true, ReadyAt = clock.Now });
            host.Context.SaveChanges();
        }

        public void Dispose()
        {
            cache.Dispose();
            host.Dispose();
        }

        // ---- With deposits off, nothing changes

        [Fact]
        public async Task A_sessions_page_gets_its_description_as_words_and_as_a_document_when_it_has_one()
        {
            var before = await Session();
            Assert.Equal(("An hour together", (string?)null), (before.Description, before.DescriptionDoc?.GetRawText()));

            var doc = Elysian.Tests.RichText.Docs.Doc(Elysian.Tests.RichText.Docs.P(Elysian.Tests.RichText.Docs.T("An hour "), Elysian.Tests.RichText.Docs.T("together", "bold")));
            var product = await host.Context.Products.SingleAsync(p => p.ProductId == 7);
            product.DescriptionJson = doc;
            await host.Context.SaveChangesAsync();

            var after = await Session();
            Assert.Equal(("An hour together", doc), (after.Description, after.DescriptionDoc?.GetRawText()));
        }

        [Fact]
        public async Task With_deposits_off_a_booking_is_a_request_as_before()
        {
            booking.DepositMode = BookingDepositModes.Off;

            var result = await Book();

            Assert.Equal(BookingStatus.Booked, result.Status);
            Assert.Null(result.Payment);
            Assert.Empty(gateway.Checkouts);

            var held = Assert.Single(calendar.Events.Values);
            Assert.True(held.Tentative);
            Assert.Equal("PENDING – Family Session – Dana Castillo", held.Summary);
            Assert.Contains("Status: PENDING DEPOSIT.", held.Description);

            var record = await host.OtherContext().SessionBookings.SingleAsync();
            Assert.Equal(SessionBookingStatuses.Requested, record.Status);
            Assert.Null(record.DepositCents);
            Assert.Null(record.HoldEndsAt);

            Assert.Equal(2, sent.Count);
            Assert.Contains("collect your deposit", sent[0].TextBody);
            Assert.DoesNotContain("couldn't be taken online", sent[1].TextBody);
        }

        [Fact]
        public async Task A_site_that_is_not_offered_payments_takes_requests_even_with_deposits_switched_on()
        {
            stripe.Tenants = "someone-else";

            var result = await Book();

            Assert.Equal(BookingStatus.Booked, result.Status);
            Assert.Empty(gateway.Checkouts);
            Assert.DoesNotContain("couldn't be taken online", sent[1].TextBody);
        }

        [Fact]
        public async Task An_account_that_cannot_take_payments_means_a_request_and_no_attempt_at_Stripe()
        {
            var account = await host.Context.PaymentAccounts.SingleAsync();
            account.CanTakePayments = false;
            await host.Context.SaveChangesAsync();

            var result = await Book();

            Assert.Equal(BookingStatus.Booked, result.Status);
            Assert.Empty(gateway.Checkouts);
            Assert.Equal(SessionBookingStatuses.Requested, (await host.OtherContext().SessionBookings.SingleAsync()).Status);
        }

        // ---- Holding a time for a deposit

        [Fact]
        public async Task A_deposit_to_book_holds_the_time_and_sends_the_client_to_Stripe_without_emailing_anyone()
        {
            var result = await Book();

            Assert.Equal(BookingStatus.PaymentRequired, result.Status);
            Assert.Null(result.Booking);
            Assert.Equal(FakePaymentGateway.Url("cs_test_1"), result.Payment!.PaymentUrl);
            Assert.Equal(10000, result.Payment.DepositCents);
            Assert.Equal(clock.Now.AddMinutes(BookingPayments.HoldMinutes), result.Payment.HoldEndsAt);
            Assert.Empty(sent);

            var checkout = Assert.Single(gateway.Checkouts);
            Assert.Equal("acct_1", checkout.AccountId);
            Assert.Equal("test", checkout.TenantIdentifier);
            Assert.Equal(10000, checkout.AmountCents);
            Assert.Equal("Deposit: Family Session", checkout.Title);
            Assert.Equal("dana@example.com", checkout.CustomerEmail);
            Assert.Equal(result.Payment.HoldEndsAt, checkout.ExpiresAt);
            // Paid: on to the booking's own page. Gone back without paying: back to the session, to choose again.
            Assert.StartsWith($"https://{Site}/booking/confirmed?paid=", checkout.SuccessUrl);
            Assert.StartsWith($"https://{Site}/booking/{Slug}?cancelled=", checkout.CancelUrl);

            var record = await host.OtherContext().SessionBookings.SingleAsync();
            Assert.Equal(checkout.BookingId, record.SessionBookingId);
            Assert.Equal(SessionBookingStatuses.PendingPayment, record.Status);
            Assert.Equal(10000, record.DepositCents);
            Assert.Equal(result.Payment.HoldEndsAt, record.HoldEndsAt);
            Assert.NotNull(record.CalendarSyncedAt);
            // Only the token's hash is kept
            Assert.Equal(BookingLinkTokens.Hash(Token()), record.LinkTokenHash);
            Assert.DoesNotContain(Token(), record.LinkTokenHash);

            var payment = await host.OtherContext().BookingPayments.SingleAsync();
            Assert.Equal(record.SessionBookingId, payment.SessionBookingId);
            Assert.Equal((10000, "usd", false, "cs_test_1", BookingPaymentStatuses.Pending),
                (payment.AmountCents, payment.Currency, payment.IsLive, payment.CheckoutSessionId, payment.Status));

            var held = Assert.Single(calendar.Events);
            Assert.Equal(record.CalendarEventId, held.Key);
            Assert.True(held.Value.Tentative);
            Assert.StartsWith(BookingEvents.PendingPrefix, held.Value.Summary);
            Assert.Contains("AWAITING PAYMENT of the $100 deposit", held.Value.Description);
        }

        [Fact]
        public async Task The_held_time_is_not_offered_to_anyone_else()
        {
            await Book();

            var other = await Book(email: "someone.else@example.com");

            Assert.Equal(BookingStatus.Conflict, other.Status);
            Assert.Single(gateway.Checkouts);
        }

        [Theory]
        [InlineData(10000, 450d, false, 10000)]
        // A session that costs less than the deposit asks for its price
        [InlineData(10000, 60d, false, 6000)]
        // A "from" price is only a starting point, so there is nothing to cap by
        [InlineData(10000, 60d, true, 10000)]
        [InlineData(10000, null, false, 10000)]
        [InlineData(10000, 62.5, false, 6250)]
        public void The_deposit_is_the_sites_amount_and_never_more_than_a_fixed_price(int deposit, double? price, bool from, int expected) =>
            Assert.Equal(expected, Deposits.Amount(deposit, price is double p ? (decimal)p : null, from));

        [Theory]
        [InlineData(0, 450d)]
        [InlineData(99, 450d)]
        [InlineData(500_001, null)]
        // A free session, or one under a dollar: nothing sensible to charge
        [InlineData(10000, 0d)]
        [InlineData(10000, 0.5)]
        public void An_amount_outside_the_limits_is_no_deposit(int deposit, double? price) =>
            Assert.Null(Deposits.Amount(deposit, price is double p ? (decimal)p : null, false));

        // ---- Paid

        [Fact]
        public async Task Paying_confirms_the_booking_its_calendar_event_and_emails_both_once()
        {
            await Book();
            Pay();

            var status = await Status();

            Assert.Equal(PublicBookingStates.Confirmed, status.State);
            Assert.Equal((Slug, "Family Session", start, "Dana Castillo", "dana@example.com", 10000),
                (status.Slug, status.Title, status.Start, status.Name, status.Email, status.DepositCents!.Value));
            Assert.Null(status.PaymentUrl);

            var record = await host.OtherContext().SessionBookings.SingleAsync();
            Assert.Equal(SessionBookingStatuses.Confirmed, record.Status);
            Assert.NotNull(record.CalendarSyncedAt);
            var payment = await host.OtherContext().BookingPayments.SingleAsync();
            Assert.Equal((BookingPaymentStatuses.Paid, "pi_cs_test_1", clock.Now), (payment.Status, payment.PaymentId, payment.PaidAt!.Value));

            var confirmed = Assert.Single(calendar.Events.Values);
            Assert.False(confirmed.Tentative);
            Assert.Equal("Family Session – Dana Castillo", confirmed.Summary);
            Assert.Contains("Status: CONFIRMED. Deposit of $100 paid online", confirmed.Description);
            Assert.Contains("Email: dana@example.com", confirmed.Description);

            Assert.Equal(2, sent.Count);
            Assert.Equal("dana@example.com", sent[0].To);
            Assert.Contains("Your session is confirmed", sent[0].TextBody);
            Assert.Contains("Deposit paid: $100", sent[0].TextBody);
            Assert.Contains("Riverside Park", sent[0].TextBody);
            Assert.Equal("owner@example.com", sent[1].To);
            Assert.Contains("deposit is paid", sent[1].TextBody);
            Assert.Contains("on your calendar as confirmed", sent[1].TextBody);

            // Asked again, by the page or by Stripe's event: nothing more happens
            await Status();
            await Sweep();
            Assert.Equal(2, sent.Count);
            Assert.Empty(gateway.Expired);
        }

        [Fact]
        public async Task Stripes_event_arriving_before_the_clients_page_confirms_it_just_the_same()
        {
            await Book();
            Pay();

            await Sweep();
            Assert.Equal(SessionBookingStatuses.Confirmed, (await host.OtherContext().SessionBookings.SingleAsync()).Status);
            Assert.Equal(2, sent.Count);

            Assert.Equal(PublicBookingStates.Confirmed, (await Status()).State);
            Assert.Equal(2, sent.Count);
        }

        [Fact]
        public async Task Two_settling_at_the_same_moment_confirm_once_and_email_once()
        {
            await Book();
            Pay();

            // This request has read the hold and its payment, and is asking Stripe...
            var stale = await host.Context.SessionBookings.SingleAsync();
            gateway.BeforeAnswer = async () =>
            {
                // ...when another finishes first
                gateway.BeforeAnswer = null;
                await using var other = host.OtherContext();
                await Services(other).Payments.SettleAsync(await other.SessionBookings.SingleAsync(), release: false, default);
            };

            await Services(host.Context).Payments.SettleAsync(stale, release: false, default);

            Assert.Equal(2, sent.Count);
            Assert.Equal(SessionBookingStatuses.Confirmed, stale.Status);
            Assert.Equal(BookingPaymentStatuses.Paid, (await host.OtherContext().BookingPayments.SingleAsync()).Status);
        }

        [Fact]
        public async Task A_hold_someone_else_has_already_settled_is_read_again_and_left_alone()
        {
            await Book();
            Pay();
            var stale = await host.Context.SessionBookings.SingleAsync();
            await using (var other = host.OtherContext())
            {
                await Services(other).Payments.SettleAsync(await other.SessionBookings.SingleAsync(), release: false, default);
            }

            await Services(host.Context).Payments.SettleAsync(stale, release: false, default);

            Assert.Equal(2, sent.Count);
            Assert.Equal(SessionBookingStatuses.Confirmed, stale.Status);
        }

        [Fact]
        public async Task A_paid_booking_is_confirmed_even_when_the_calendar_cannot_be_changed_and_the_calendar_is_tried_again()
        {
            await Book();
            Pay();
            calendar.FailChanges = true;

            Assert.Equal(PublicBookingStates.Confirmed, (await Status()).State);

            var record = await host.OtherContext().SessionBookings.SingleAsync();
            Assert.Equal(SessionBookingStatuses.Confirmed, record.Status);
            Assert.Null(record.CalendarSyncedAt);
            Assert.True(Assert.Single(calendar.Events.Values).Tentative);
            Assert.Equal(2, sent.Count);
            Assert.Contains("calendar couldn't be updated just now", sent[1].TextBody);

            calendar.FailChanges = false;
            await Sweep();

            Assert.False(Assert.Single(calendar.Events.Values).Tentative);
            Assert.NotNull((await host.OtherContext().SessionBookings.SingleAsync()).CalendarSyncedAt);
            Assert.Equal(2, sent.Count);
        }

        // ---- Not paid

        [Fact]
        public async Task While_the_client_is_still_paying_nothing_changes_and_they_can_carry_on()
        {
            await Book();
            clock.Now = clock.Now.AddMinutes(10);

            var status = await Status();
            await Sweep();

            Assert.Equal(PublicBookingStates.AwaitingPayment, status.State);
            Assert.Equal(FakePaymentGateway.Url("cs_test_1"), status.PaymentUrl);
            Assert.NotNull(status.HoldEndsAt);
            Assert.Empty(gateway.Expired);
            Assert.Single(calendar.Events);
            Assert.Empty(sent);
        }

        [Fact]
        public async Task Going_back_without_paying_lets_the_time_go_at_once_after_closing_it_at_Stripe()
        {
            await Book();

            var status = await Release();

            Assert.Equal(PublicBookingStates.Released, status.State);
            Assert.Null(status.PaymentUrl);
            Assert.Equal(["cs_test_1"], gateway.Expired);
            Assert.Empty(calendar.Events);
            Assert.Empty(sent);
            Assert.Equal(SessionBookingStatuses.Expired, (await host.OtherContext().SessionBookings.SingleAsync()).Status);
            Assert.Equal(BookingPaymentStatuses.Expired, (await host.OtherContext().BookingPayments.SingleAsync()).Status);

            // The time is open again
            Assert.Equal(BookingStatus.PaymentRequired, (await Book(email: "someone.else@example.com")).Status);
        }

        [Fact]
        public async Task Letting_go_of_a_hold_that_was_paid_in_the_same_moment_confirms_it_instead()
        {
            await Book();
            Pay();

            var status = await Release();

            Assert.Equal(PublicBookingStates.Confirmed, status.State);
            Assert.Single(calendar.Events);
            Assert.Equal(2, sent.Count);
        }

        [Fact]
        public async Task A_payment_that_lands_while_the_hold_is_being_let_go_wins()
        {
            await Book();
            clock.Now = clock.Now.AddMinutes(BookingPayments.HoldMinutes + 1);
            // Stripe still showed it open when asked, and it was paid before it could be closed
            gateway.PayOnExpire = true;

            await Sweep();

            Assert.Equal(SessionBookingStatuses.Confirmed, (await host.OtherContext().SessionBookings.SingleAsync()).Status);
            Assert.Single(calendar.Events);
            Assert.Equal(2, sent.Count);
        }

        [Fact]
        public async Task The_sweep_lets_go_of_a_hold_that_ran_out_and_leaves_one_that_has_not()
        {
            await Book();

            clock.Now = clock.Now.AddMinutes(BookingPayments.HoldMinutes - 1);
            await Sweep();
            Assert.Equal(SessionBookingStatuses.PendingPayment, (await host.OtherContext().SessionBookings.SingleAsync()).Status);

            clock.Now = clock.Now.AddMinutes(2);
            await Sweep();

            Assert.Equal(SessionBookingStatuses.Expired, (await host.OtherContext().SessionBookings.SingleAsync()).Status);
            Assert.Equal(["cs_test_1"], gateway.Expired);
            Assert.Empty(calendar.Events);
            Assert.Empty(sent);
        }

        [Fact]
        public async Task A_hold_whose_checkout_Stripe_already_expired_is_let_go()
        {
            await Book();
            gateway.CheckoutStates["cs_test_1"] = CheckoutStatus.Expired;

            Assert.Equal(PublicBookingStates.Released, (await Status()).State);
            Assert.Empty(calendar.Events);
        }

        [Fact]
        public async Task When_Stripe_cannot_be_asked_nothing_is_let_go_and_what_is_known_is_shown()
        {
            await Book();
            clock.Now = clock.Now.AddMinutes(BookingPayments.HoldMinutes + 5);
            gateway.FailCheckoutReads = true;

            var status = await Status();
            var released = await Release();
            await Sweep();

            Assert.Equal(PublicBookingStates.AwaitingPayment, status.State);
            Assert.Equal(PublicBookingStates.AwaitingPayment, released.State);
            Assert.Equal(SessionBookingStatuses.PendingPayment, (await host.OtherContext().SessionBookings.SingleAsync()).Status);
            Assert.Single(calendar.Events);
        }

        [Fact]
        public async Task When_the_calendar_event_cannot_be_removed_the_hold_is_still_let_go_and_the_removal_is_tried_again()
        {
            await Book();
            calendar.FailChanges = true;

            Assert.Equal(PublicBookingStates.Released, (await Release()).State);
            Assert.Single(calendar.Events);

            calendar.FailChanges = false;
            await Sweep();

            Assert.Empty(calendar.Events);
        }

        // ---- The same client again

        [Fact]
        public async Task Sending_the_form_again_while_paying_returns_the_same_page_and_holds_nothing_twice()
        {
            var first = await Book();

            var second = await Book();

            Assert.Equal(BookingStatus.PaymentRequired, second.Status);
            Assert.Equal(first.Payment, second.Payment);
            Assert.Single(gateway.Checkouts);
            Assert.Single(calendar.Events);
            Assert.Single(await host.OtherContext().SessionBookings.ToListAsync());
        }

        [Fact]
        public async Task Sending_the_form_again_after_paying_says_booked()
        {
            await Book();
            Pay();

            var again = await Book();

            Assert.Equal(BookingStatus.Booked, again.Status);
            Assert.Equal("Family Session", again.Booking!.Title);
            Assert.Single(gateway.Checkouts);
            Assert.Equal(2, sent.Count);
        }

        [Fact]
        public async Task The_same_client_can_hold_the_same_time_again_after_letting_it_go()
        {
            await Book();
            var firstEvent = calendar.Events.Keys.Single();
            await Release();

            var again = await Book();

            Assert.Equal(BookingStatus.PaymentRequired, again.Status);
            Assert.Equal(FakePaymentGateway.Url("cs_test_2"), again.Payment!.PaymentUrl);
            // A calendar never gives an event's id back once it is removed
            Assert.NotEqual(firstEvent, calendar.Events.Keys.Single());
            Assert.Equal(2, (await host.OtherContext().SessionBookings.ToListAsync()).Count);
        }

        // ---- When the deposit can't be taken, the booking still goes through

        [Fact]
        public async Task When_Stripe_refuses_the_deposit_the_booking_goes_through_as_a_request_and_the_photographer_is_told()
        {
            gateway.FailCheckouts = true;
            gateway.Status = new PaymentAccountStatus(false, true);

            var result = await Book();

            Assert.Equal(BookingStatus.Booked, result.Status);
            Assert.Null(result.Payment);

            var record = await host.OtherContext().SessionBookings.SingleAsync();
            Assert.Equal(SessionBookingStatuses.Requested, record.Status);
            Assert.Null(record.DepositCents);
            Assert.Null(record.HoldEndsAt);
            Assert.Empty(await host.OtherContext().BookingPayments.ToListAsync());

            var requested = Assert.Single(calendar.Events);
            Assert.Equal(record.CalendarEventId, requested.Key);
            Assert.Contains("Status: PENDING DEPOSIT.", requested.Value.Description);

            Assert.Equal(2, sent.Count);
            Assert.Contains("collect your deposit", sent[0].TextBody);
            Assert.DoesNotContain("couldn't be taken", sent[0].TextBody);
            Assert.Contains(BookingEmails.DepositNotTaken, sent[1].TextBody);

            // What Stripe now says about the account is kept, so the next booking doesn't try
            Assert.False((await host.OtherContext().PaymentAccounts.SingleAsync()).CanTakePayments);

            // And the sweep has nothing of it to let go
            clock.Now = clock.Now.AddHours(2);
            await Sweep();
            Assert.Single(calendar.Events);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("localhost:5173")]
        [InlineData("evil.example.com/path")]
        [InlineData("user@evil.example.com")]
        public async Task Without_a_plain_site_address_to_come_back_to_no_deposit_is_taken(string? siteHost)
        {
            var result = await Book(siteHost: siteHost);

            Assert.Equal(BookingStatus.Booked, result.Status);
            Assert.Empty(gateway.Checkouts);
            Assert.Contains(BookingEmails.DepositNotTaken, sent[1].TextBody);
        }

        [Fact]
        public async Task When_the_calendar_cannot_take_the_hold_there_is_no_booking_and_nothing_can_be_paid()
        {
            calendar.FailCreates = true;

            var result = await Book();

            Assert.Equal(BookingStatus.Unavailable, result.Status);
            Assert.Equal(["cs_test_1"], gateway.Expired);
            Assert.Equal(SessionBookingStatuses.Expired, (await host.OtherContext().SessionBookings.SingleAsync()).Status);
            Assert.Equal(BookingPaymentStatuses.Expired, (await host.OtherContext().BookingPayments.SingleAsync()).Status);
            Assert.Empty(sent);
        }

        [Fact]
        public async Task A_bot_gets_a_quiet_yes_and_nothing_is_held()
        {
            var result = await Book(website: "https://spam.example");

            Assert.Equal(BookingStatus.Booked, result.Status);
            Assert.Empty(gateway.Checkouts);
            Assert.Empty(calendar.Events);
        }

        // ---- The client's link

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("short")]
        [InlineData("not/a/token/not/a/token/not/a/token/not/a/t")]
        public async Task A_token_that_is_not_one_finds_nothing(string? token)
        {
            await Book();

            await Assert.ThrowsAsync<NotFoundException>(() => Status(token));
            await Assert.ThrowsAsync<NotFoundException>(() => Release(token));
        }

        [Fact]
        public async Task A_well_formed_token_that_matches_no_booking_finds_nothing_and_lets_nothing_go()
        {
            await Book();

            await Assert.ThrowsAsync<NotFoundException>(() => Release(BookingLinkTokens.New()));

            Assert.Empty(gateway.Expired);
            Assert.Single(calendar.Events);
        }

        [Fact]
        public void Tokens_are_long_random_and_safe_in_an_address()
        {
            var tokens = Enumerable.Range(0, 50).Select(_ => BookingLinkTokens.New()).ToList();

            Assert.Equal(50, tokens.Distinct().Count());
            Assert.All(tokens, t => Assert.True(BookingLinkTokens.IsWellFormed(t)));
            Assert.All(tokens, t => Assert.Equal(Uri.EscapeDataString(t), t));
        }

        [Fact]
        public void The_requests_a_client_sends_keep_their_token_out_of_the_log()
        {
            var token = BookingLinkTokens.New();

            Assert.DoesNotContain(token, new GetBookingStatusQuery(token).ToString());
            Assert.DoesNotContain(token, new ReleaseBookingHoldCommand(token).ToString());
        }

        // ---- What the admin app and the site are told

        [Fact]
        public async Task The_bookings_list_shows_a_hold_as_awaiting_payment_a_paid_one_as_confirmed_and_never_one_let_go()
        {
            await Book();
            var held = Assert.Single((await Bookings()).Bookings);
            Assert.Equal(BookingListStates.AwaitingPayment, held.State);
            Assert.Equal((10000, false), (held.Details!.DepositCents!.Value, held.Details.DepositPaid));

            Pay();
            await Status();
            var paid = Assert.Single((await Bookings()).Bookings);
            Assert.Equal(BookingListStates.Confirmed, paid.State);
            Assert.Equal((10000, true), (paid.Details!.DepositCents!.Value, paid.Details.DepositPaid));
        }

        [Fact]
        public async Task A_hold_that_was_let_go_is_not_listed_even_while_its_event_is_still_on_the_calendar()
        {
            await Book();
            calendar.FailChanges = true;
            await Release();
            Assert.Single(calendar.Events);

            Assert.Empty((await Bookings()).Bookings);
        }

        [Fact]
        public async Task A_session_says_what_deposit_is_due_only_while_one_is_really_taken()
        {
            Assert.Equal(10000, (await Session()).DepositCents);

            booking.DepositMode = BookingDepositModes.Off;
            Assert.Null((await Session()).DepositCents);

            booking.DepositMode = BookingDepositModes.Required;
            var account = await host.Context.PaymentAccounts.SingleAsync();
            account.CanTakePayments = false;
            await host.Context.SaveChangesAsync();
            Assert.Null((await Session()).DepositCents);
        }

        // ---- The owner's settings

        [Fact]
        public async Task An_owner_switches_deposits_on_with_an_amount()
        {
            booking.DepositMode = BookingDepositModes.Off;
            booking.DepositCents = 0;

            var saved = await SaveDeposits(BookingDepositModes.Required, 7500);

            Assert.Equal(new DepositSettingsModel(BookingDepositModes.Required, 7500, IsLive: true), saved);
            Assert.Equal((100, 500_000), (saved.MinCents, saved.MaxCents));
            var stored = await host.OtherContext().TenantSettings.SingleAsync(s => s.Section == BookingSettings.SectionName);
            Assert.Contains("\"DepositMode\":\"Required\"", stored.Json);
            Assert.Contains("\"DepositCents\":7500", stored.Json);
        }

        [Theory]
        [InlineData("Required", null)]
        [InlineData("Required", 99)]
        [InlineData("Required", 500_001)]
        [InlineData("Sometimes", 5000)]
        [InlineData(null, 5000)]
        public async Task Deposit_settings_that_make_no_sense_are_refused(string? mode, int? amount) =>
            await Assert.ThrowsAsync<CustomValidationException>(() => SaveDeposits(mode, amount));

        [Fact]
        public async Task Deposits_cannot_be_switched_on_before_the_account_can_take_payments()
        {
            var account = await host.Context.PaymentAccounts.SingleAsync();
            account.CanTakePayments = false;
            await host.Context.SaveChangesAsync();

            await Assert.ThrowsAsync<CustomValidationException>(() => SaveDeposits(BookingDepositModes.Required, 5000));
            // Switching them off is always allowed
            Assert.Equal(BookingDepositModes.Off, (await SaveDeposits(BookingDepositModes.Off, null)).Mode);
        }

        [Fact]
        public async Task Disconnecting_Stripe_switches_deposits_off_so_reconnecting_does_not_quietly_charge_clients()
        {
            var connections = Services(host.Context).Connections;
            await new DisconnectPaymentsCommandHandler(host.Context, connections, clock, cache, host.TenantAccessor,
                NullLogger<DisconnectPaymentsCommandHandler>.Instance).Handle(new DisconnectPaymentsCommand(), default);

            var stored = await host.OtherContext().TenantSettings.SingleAsync(s => s.Section == BookingSettings.SectionName);
            Assert.Contains("\"DepositMode\":\"Off\"", stored.Json);
        }

        [Fact]
        public void Only_an_owner_changes_whether_clients_are_charged()
        {
            Assert.Equal(PolicyNames.MemberWrite, typeof(SaveDepositSettingsCommand).GetCustomAttribute<AuthorizeAttribute>()!.Policy);
            Assert.Equal(PolicyNames.PhotoRead, typeof(GetDepositSettingsQuery).GetCustomAttribute<AuthorizeAttribute>()!.Policy);
            // A client has no sign-in: the token is the key
            Assert.Empty(typeof(GetBookingStatusQuery).GetCustomAttributes<AuthorizeAttribute>());
            Assert.Empty(typeof(ReleaseBookingHoldCommand).GetCustomAttributes<AuthorizeAttribute>());
        }

        // ---- The daily look at the account

        [Fact]
        public async Task The_owner_is_told_the_day_Stripe_pauses_the_account_and_only_once()
        {
            gateway.Status = new PaymentAccountStatus(false, true);

            Assert.Equal("Paused by Stripe; the owner was told", await CheckAccount());
            Assert.Equal("Action needed: Stripe has paused payments on your account", Assert.Single(sent).Subject);

            Assert.Equal("Not ready", await CheckAccount());
            Assert.Single(sent);
        }

        [Fact]
        public async Task A_healthy_account_is_checked_quietly()
        {
            Assert.Equal("Ready", await CheckAccount());
            Assert.Empty(sent);
            Assert.Equal(clock.Now, (await host.OtherContext().PaymentAccounts.SingleAsync()).LastCheckedAt);
        }

        // ---- Events from Stripe, and the sweep across sites

        [Fact]
        public async Task An_event_Stripe_signed_queues_that_sites_payments_to_be_settled()
        {
            gateway.Event = new PaymentEvent("evt_1", "checkout.session.completed", "acct_1", false);

            var (result, queued) = await Receive("good");

            Assert.Equal(WebhookResult.Accepted, result);
            Assert.Equal([new TenantJobMessage("test", TenantJobCatalog.PaymentSettle), new TenantJobMessage("test", TenantJobCatalog.InvoicePaymentSettle),
                new TenantJobMessage("test", TenantJobCatalog.StayPaymentSettle), new TenantJobMessage("test", TenantJobCatalog.ShopOrderSettle)], queued);
        }

        [Fact]
        public async Task An_event_with_a_bad_signature_is_refused_and_nothing_is_queued()
        {
            gateway.Event = new PaymentEvent("evt_1", "checkout.session.completed", "acct_1", false);

            var (result, queued) = await Receive("forged");

            Assert.Equal(WebhookResult.Rejected, result);
            Assert.Empty(queued);
        }

        [Theory]
        // Not something a deposit follows
        [InlineData("customer.created", "acct_1", false)]
        // An account no site here uses
        [InlineData("checkout.session.completed", "acct_other", false)]
        // About the platform's own account
        [InlineData("checkout.session.completed", null, false)]
        // A live event reaching a deployment that runs on a sandbox key
        [InlineData("checkout.session.completed", "acct_1", true)]
        public async Task An_event_that_is_not_for_us_is_received_and_ignored(string type, string? account, bool live)
        {
            gateway.Event = new PaymentEvent("evt_1", type, account, live);

            var (result, queued) = await Receive("good");

            Assert.Equal(WebhookResult.Accepted, result);
            Assert.Empty(queued);
        }

        [Fact]
        public async Task The_sweep_queues_only_sites_with_a_hold_past_its_end_or_a_calendar_event_still_waiting()
        {
            await using var platform = Platform();
            platform.Tenants.AddRange(
                new ElysianTenantInfo { Id = "t-due", Identifier = "due" },
                new ElysianTenantInfo { Id = "t-paying", Identifier = "paying" },
                new ElysianTenantInfo { Id = "t-behind", Identifier = "behind" },
                new ElysianTenantInfo { Id = "t-requests", Identifier = "requests" });
            platform.SessionBookings.AddRange(
                Row("t-due", SessionBookingStatuses.PendingPayment, holdEnds: clock.Now.AddMinutes(-1), synced: clock.Now),
                Row("t-paying", SessionBookingStatuses.PendingPayment, holdEnds: clock.Now.AddMinutes(20), synced: clock.Now),
                Row("t-behind", SessionBookingStatuses.Confirmed, holdEnds: clock.Now.AddHours(-1), synced: null),
                Row("t-requests", SessionBookingStatuses.Requested, holdEnds: null, synced: null));
            await platform.SaveChangesAsync();

            var queue = new RecordingQueue();
            var result = await new EnqueueDuePaymentSettlesCommandHandler(platform, queue, clock,
                NullLogger<EnqueueDuePaymentSettlesCommandHandler>.Instance).Handle(new EnqueueDuePaymentSettlesCommand(), default);

            Assert.Equal(new EnqueueTenantJobsResult(2, 0), result);
            Assert.Equal(["behind", "due"], queue.Messages.Select(m => m.Tenant).Order());
            Assert.All(queue.Messages, m => Assert.Equal(TenantJobCatalog.PaymentSettle, m.Job));
        }

        [Fact]
        public void The_jobs_are_in_the_catalog_and_settling_is_never_queued_for_every_site_at_once()
        {
            var settle = TenantJobCatalog.Find(TenantJobCatalog.PaymentSettle)!;
            Assert.True(settle.OnRequest);
            Assert.IsType<SettleBookingPaymentsCommand>(settle.CreateRequest());

            var check = TenantJobCatalog.Find(TenantJobCatalog.PaymentAccountCheck)!;
            Assert.False(check.OnRequest);
            Assert.IsType<CheckPaymentAccountCommand>(check.CreateRequest());
        }

        // ---- What Stripe is asked for

        [Fact]
        public void A_deposits_checkout_is_one_card_payment_to_the_sites_own_account_with_no_fee_for_the_platform()
        {
            var booking = Guid.NewGuid();
            var options = StripePaymentGateway.CheckoutOptions(new NewCheckout("acct_1", booking, "aspen", 6250, "Deposit: Family Session", "Sunday at 8",
                "dana@example.com", "https://www.example.com/booking/family?paid=t", "https://www.example.com/booking/family?cancelled=t",
                new DateTimeOffset(2026, 12, 1, 15, 31, 0, TimeSpan.FromHours(-5))));

            Assert.Equal("payment", options.Mode);
            Assert.Equal(["card"], options.AllowedPaymentMethodTypes);
            var item = Assert.Single(options.LineItems);
            Assert.Equal((1L, "usd", 6250L, "Deposit: Family Session"),
                (item.Quantity!.Value, item.PriceData.Currency, item.PriceData.UnitAmount!.Value, item.PriceData.ProductData.Name));
            Assert.Equal("dana@example.com", options.CustomerEmail);
            Assert.Equal(booking.ToString(), options.ClientReferenceId);
            Assert.Equal(new DateTime(2026, 12, 1, 20, 31, 0, DateTimeKind.Utc), options.ExpiresAt);
            Assert.Equal("aspen", options.Metadata["tenant"]);
            Assert.Equal(booking.ToString(), options.PaymentIntentData.Metadata["booking"]);
            Assert.Null(options.PaymentIntentData.ApplicationFeeAmount);
            Assert.Null(options.PaymentIntentData.TransferData);
            Assert.Null(options.ManagedPayments);
        }

        [Theory]
        [InlineData("open", "unpaid", CheckoutStatus.Open)]
        [InlineData("complete", "paid", CheckoutStatus.Paid)]
        [InlineData("complete", "no_payment_required", CheckoutStatus.Paid)]
        // Finished at Stripe but the money hasn't arrived: never confirmed on that
        [InlineData("complete", "unpaid", CheckoutStatus.Open)]
        [InlineData("expired", "unpaid", CheckoutStatus.Expired)]
        [InlineData(null, null, CheckoutStatus.Open)]
        public void Only_what_Stripe_says_was_paid_is_paid(string? status, string? paymentStatus, CheckoutStatus expected) =>
            Assert.Equal(expected, StripePaymentGateway.State(status, paymentStatus, "pi_1", "https://checkout.stripe.com/c/pay/cs_1").Status);

        [Fact]
        public void A_checkouts_address_is_only_given_while_it_can_still_be_paid()
        {
            Assert.Equal("https://checkout.stripe.com/x", StripePaymentGateway.State("open", "unpaid", null, "https://checkout.stripe.com/x").Url);
            Assert.Null(StripePaymentGateway.State("complete", "unpaid", null, "https://checkout.stripe.com/x").Url);
            Assert.Null(StripePaymentGateway.State("expired", "unpaid", null, "https://checkout.stripe.com/x").Url);
            Assert.Equal("pi_1", StripePaymentGateway.State("complete", "paid", "pi_1", null).PaymentId);
        }

        [Fact]
        public void An_event_is_believed_only_with_Stripes_signature_over_the_exact_body()
        {
            const string secret = "whsec_test_placeholder";
            const string body = """{"id":"evt_1","object":"event","api_version":"2025-01-27.acacia","type":"checkout.session.completed","account":"acct_1","livemode":false,"created":1,"data":{"object":{"id":"cs_test_1","object":"checkout.session"}}}""";
            var stamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string Sign(string key, string payload, long at) => $"t={at},v1=" + Convert.ToHexString(
                System.Security.Cryptography.HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key), System.Text.Encoding.UTF8.GetBytes($"{at}.{payload}"))).ToLowerInvariant();

            var gatewayWithSecret = new StripePaymentGateway(Options.Create(new StripeSettings { SecretKey = "sk_test_x", AdminAppUrl = "https://manage.example.com", WebhookSecret = secret }));

            Assert.Equal(new PaymentEvent("evt_1", "checkout.session.completed", "acct_1", false), gatewayWithSecret.ReadEvent(body, Sign(secret, body, stamp)));

            // Signed with another secret, a body changed after signing, an old delivery replayed, no signature
            Assert.Null(gatewayWithSecret.ReadEvent(body, Sign("whsec_other", body, stamp)));
            Assert.Null(gatewayWithSecret.ReadEvent(body.Replace("acct_1", "acct_2"), Sign(secret, body, stamp)));
            Assert.Null(gatewayWithSecret.ReadEvent(body, Sign(secret, body, stamp - 3600)));
            Assert.Null(gatewayWithSecret.ReadEvent(body, null));
            Assert.Null(gatewayWithSecret.ReadEvent("not json", Sign(secret, "not json", stamp)));

            // A setting that holds something other than a signing secret (a Key Vault reference nobody has
            // filled in yet arrives as its own text) believes nothing, even signed with exactly that text
            const string reference = "@Microsoft.KeyVault(SecretUri=https://vault.example/secrets/stripe-sandbox-webhook-secret/)";
            var unresolved = new StripePaymentGateway(Options.Create(new StripeSettings { SecretKey = "sk_test_x", AdminAppUrl = "https://manage.example.com", WebhookSecret = reference }));
            Assert.Null(unresolved.ReadEvent(body, Sign(reference, body, stamp)));

            // The sandbox's door believes the sandbox's own secret and not the platform's
            var both = new StripeSettings { SecretKey = "sk_live_x", AdminAppUrl = "https://manage.example.com", WebhookSecret = secret, SandboxSecretKey = "sk_test_y", SandboxWebhookSecret = "whsec_sandbox" };
            var sandboxDoor = StripePaymentGateway.ForSandbox(both);
            Assert.NotNull(sandboxDoor.ReadEvent(body, Sign("whsec_sandbox", body, stamp)));
            Assert.Null(sandboxDoor.ReadEvent(body, Sign(secret, body, stamp)));
            Assert.False(sandboxDoor.IsLive);

            // With no secret set up, nothing is believed
            var noSecret = new StripePaymentGateway(Options.Create(new StripeSettings { SecretKey = "sk_test_x", AdminAppUrl = "https://manage.example.com" }));
            Assert.Null(noSecret.ReadEvent(body, Sign(secret, body, stamp)));
        }

        // ---- Helpers

        private sealed record Built(BookingPayments Payments, PaymentConnections Connections, Deposits Deposits, BookingMailer Mailer,
            BookingAvailabilityService Availability, FixedTenantSettings<BookingSettings> Settings);

        /// <summary>The services one request would be given</summary>
        private Built Services(ElysianContext context)
        {
            var settings = new FixedTenantSettings<BookingSettings>(booking);
            var availability = new BookingAvailabilityService(calendar, settings, clock);
            var connections = new PaymentConnections(context, gateway, Options.Create(stripe), SiteNow, clock, new FakePaymentGateways(gateway, sandbox));
            var mailer = new BookingMailer(context, email.Object, settings,
                new FixedTenantSettings<ResendSettings>(new ResendSettings { ToEmailAddress = "owner@example.com" }), NullLogger<BookingMailer>.Instance);
            var payments = new BookingPayments(context, gateway, connections, calendar, mailer, availability, clock, NullLogger<BookingPayments>.Instance);
            return new Built(payments, connections, new Deposits(connections, settings), mailer, availability, settings);
        }

        private Task<CreateBookingResult> Book(string email = "dana@example.com", string? siteHost = Site, string? website = null, string? previewKey = null)
        {
            var built = Services(host.Context);
            var handler = new CreateBookingCommandHandler(host.Context, built.Availability, calendar, human.Object, built.Mailer, built.Deposits,
                built.Payments, built.Connections, gateway, host.TenantAccessor, clock, NullLogger<CreateBookingCommandHandler>.Instance);
            return handler.Handle(new CreateBookingCommand(start, "Dana Castillo", email, "850 555 0100", "Our first family photos", true,
                "America/Chicago", "turnstile-token", website, "Instagram") { Slug = Slug, SiteHost = siteHost, PreviewKey = previewKey }, default);
        }

        /// <summary>The token Stripe would send the client back with</summary>
        private string Token() => gateway.Checkouts[^1].SuccessUrl.Split("?paid=")[1];

        private void Pay() => gateway.CheckoutStates[$"cs_test_{gateway.Checkouts.Count}"] = CheckoutStatus.Paid;

        private Task<BookingStatusModel> Status() => Status(Token());

        private Task<BookingStatusModel> Status(string? token) =>
            new GetBookingStatusQueryHandler(Services(host.Context).Payments, NullLogger<GetBookingStatusQueryHandler>.Instance)
                .Handle(new GetBookingStatusQuery(token), default);

        private Task<BookingStatusModel> Release() => Release(Token());

        private Task<BookingStatusModel> Release(string? token) =>
            new ReleaseBookingHoldCommandHandler(Services(host.Context).Payments, NullLogger<ReleaseBookingHoldCommandHandler>.Instance)
                .Handle(new ReleaseBookingHoldCommand(token), default);

        private Task<string> Sweep() =>
            new SettleBookingPaymentsCommandHandler(host.Context, Services(host.Context).Payments, clock,
                NullLogger<SettleBookingPaymentsCommandHandler>.Instance).Handle(new SettleBookingPaymentsCommand(), default);

        private Task<string> CheckAccount()
        {
            var built = Services(host.Context);
            return new CheckPaymentAccountCommandHandler(built.Connections, built.Mailer, NullLogger<CheckPaymentAccountCommandHandler>.Instance)
                .Handle(new CheckPaymentAccountCommand(), default);
        }

        private Task<BookingListModel> Bookings() =>
            Bookings(host.OtherContext());

        private Task<BookingListModel> Bookings(ElysianContext context) =>
            new GetBookingsQueryHandler(context, calendar, clock, Services(context).Deposits, NullLogger<GetBookingsQueryHandler>.Instance)
                .Handle(new GetBookingsQuery(), default);

        private Task<BookingSessionModel> Session(string? previewKey = null) =>
            new GetBookingSessionQueryHandler(host.Context, Mock.Of<IPhotoStorage>(), host.TenantAccessor, Services(host.Context).Deposits)
                .Handle(new GetBookingSessionQuery(Slug, previewKey), default);

        private Task<DepositSettingsModel> SaveDeposits(string? mode, int? amount) =>
            new SaveDepositSettingsCommandHandler(host.Context, cache, Services(host.Context).Connections, host.TenantAccessor,
                new FixedTenantSettings<BookingSettings>(booking)).Handle(new SaveDepositSettingsCommand(mode, amount), default);

        private static PlatformContext Platform() =>
            new(new DbContextOptionsBuilder<PlatformContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

        private async Task<(WebhookResult Result, List<TenantJobMessage> Queued)> Receive(string signature)
        {
            await using var platform = Platform();
            platform.Tenants.Add(new ElysianTenantInfo { Id = TestHost.Tenant.Id, Identifier = TestHost.Tenant.Identifier });
            platform.PaymentAccounts.Add(PlatformContext.Stamp(new PaymentAccount { TenantId = TestHost.Tenant.Id!, StripeAccountId = "acct_1" }, "test", clock.Now));
            await platform.SaveChangesAsync();

            var queue = new RecordingQueue();
            var result = await new HandlePaymentEventCommandHandler(gateway, platform, queue, NullLogger<HandlePaymentEventCommandHandler>.Instance)
                .Handle(new HandlePaymentEventCommand("{}", signature), default);
            return (result, queue.Messages);
        }

        private SessionBooking Row(string tenantId, string status, DateTimeOffset? holdEnds, DateTimeOffset? synced) =>
            PlatformContext.Stamp(new SessionBooking
            {
                SessionBookingId = Guid.NewGuid(), TenantId = tenantId, ProductId = 1, SessionSlug = "s", SessionName = "S", DurationMinutes = 60,
                Start = start, End = start.AddHours(1), ClientName = "C", ClientEmail = "c@example.com", Status = status,
                CalendarEventId = Guid.NewGuid().ToString("N"), HoldEndsAt = holdEnds, CalendarSyncedAt = synced,
            }, "test", clock.Now);

        private sealed class MutableClock(DateTimeOffset now) : TimeProvider
        {
            // Whole seconds, so times read back from a store compare equal
            public DateTimeOffset Now { get; set; } = new(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, now.Offset);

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

        /// <summary>
        /// A calendar kept in memory: what is on it blocks times as the real one's events would
        /// </summary>
        private sealed class FakeCalendar : IGoogleCalendarService
        {
            public sealed record Entry(string Summary, string Description, DateTimeOffset Start, DateTimeOffset End, bool Tentative);

            public Dictionary<string, Entry> Events { get; } = [];
            private readonly HashSet<string> used = [];

            public bool FailCreates { get; set; }

            /// <summary>Updating and removing fail, as when Google can't be reached</summary>
            public bool FailChanges { get; set; }

            public Task<List<CalendarEvent>> GetEventsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default) =>
                Task.FromResult(Events.Values.Where(e => e.Start < to && e.End > from)
                    .Select(e => CalendarEvent.Timed(e.Start, e.End) with { IsBooking = true }).ToList());

            public Task<List<TaggedCalendarEvent>> GetTaggedEventsAsync(DateTimeOffset from, DateTimeOffset to, string propertyName, string propertyValue,
                CancellationToken cancellationToken = default) =>
                Task.FromResult(Events.Where(e => e.Value.Start < to && e.Value.End > from)
                    .Select(e => new TaggedCalendarEvent(e.Key, e.Value.Summary, e.Value.Start, e.Value.End, e.Value.Tentative)).ToList());

            public Task<bool> CreateEventAsync(NewCalendarEvent calendarEvent, CancellationToken cancellationToken = default)
            {
                if (FailCreates) throw new InvalidOperationException("Google is unreachable");
                // As at Google: an id is never free again, even after its event is removed
                if (!used.Add(calendarEvent.Id)) return Task.FromResult(false);
                Events[calendarEvent.Id] = new Entry(calendarEvent.Summary, calendarEvent.Description, calendarEvent.Start, calendarEvent.End, calendarEvent.Tentative);
                return Task.FromResult(true);
            }

            public Task<bool> UpdateEventAsync(string id, CalendarEventChange change, CancellationToken cancellationToken = default)
            {
                if (FailChanges) throw new InvalidOperationException("Google is unreachable");
                if (!Events.TryGetValue(id, out var existing)) return Task.FromResult(false);
                Events[id] = existing with { Summary = change.Summary, Description = change.Description, Tentative = change.Tentative };
                return Task.FromResult(true);
            }

            public Task<bool> DeleteEventAsync(string id, CancellationToken cancellationToken = default)
            {
                if (FailChanges) throw new InvalidOperationException("Google is unreachable");
                return Task.FromResult(Events.Remove(id));
            }

            public Task<string> VerifyAccessAsync(CancellationToken cancellationToken = default) => Task.FromResult("Calendar");

            public Task<string> VerifyAccessAsync(string accessToken, CancellationToken cancellationToken = default) => Task.FromResult("Calendar");
        }
    }
}
