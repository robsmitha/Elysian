using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking.Models;
using Elysian.Application.Features.Payments;
using Elysian.Domain.Constants;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Elysian.Application.Features.Booking;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;

namespace Elysian.Tests.Payments
{
    /// <summary>
    /// A site whose payments are in sandbox: its visitors see and get what they always did, whatever its
    /// owner has set, and only a visitor holding the site's test key is asked for a deposit. That deposit is
    /// taken in the platform's sandbox, into the practice account, and everything it makes is marked a test.
    /// </summary>
    public partial class DepositBookingTests
    {
        [Fact]
        public async Task A_site_that_is_not_live_shows_and_takes_no_deposit_though_its_owner_has_them_switched_on()
        {
            NotLive();

            Assert.Null((await Session()).DepositCents);

            var result = await Book();

            Assert.Equal(BookingStatus.Booked, result.Status);
            Assert.Null(result.Payment);
            Assert.Empty(gateway.Checkouts);
            var record = await host.OtherContext().SessionBookings.SingleAsync();
            Assert.Equal(SessionBookingStatuses.Requested, record.Status);
            Assert.Null(record.DepositCents);
            Assert.False(record.IsTest);
            Assert.Empty(sandbox!.Checkouts);
            // The emails are the ones a site without deposits sends, and nothing in them says "test"
            Assert.Contains("collect your deposit", sent[0].TextBody);
            Assert.DoesNotContain("couldn't be taken online", sent[1].TextBody);
            Assert.All(sent, e => Assert.DoesNotContain("test", e.Subject, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(BookingEvents.TestPrefix, Assert.Single(calendar.Events.Values).Summary);
        }

        [Fact]
        public async Task The_owner_of_a_site_that_is_not_live_still_sets_deposits_up_and_is_told_it_is_not_live()
        {
            NotLive();

            var saved = await SaveDeposits(BookingDepositModes.Required, 15000);

            Assert.Equal((BookingDepositModes.Required, 15000, false), (saved.Mode, saved.AmountCents, saved.IsLive));
        }

        [Fact]
        public async Task A_live_sites_settings_say_so()
        {
            Assert.True((await SaveDeposits(BookingDepositModes.Required, 15000)).IsLive);
        }

        [Fact]
        public async Task The_test_key_shows_the_deposit_and_takes_it_in_the_sandbox_never_on_the_sites_own_account()
        {
            NotLive();
            var key = PreviewKey();

            Assert.Equal(10000, (await Session(key)).DepositCents);
            Assert.Equal(BookingDepositModes.Required, (await Session(key)).DepositMode);
            // The page is told it is a test, and only by the backend: nobody else's answer says so
            Assert.True((await Session(key)).IsTest);
            Assert.False((await Session()).IsTest);
            Assert.False((await Session(BookingLinkTokens.New())).IsTest);
            Assert.DoesNotContain("isTest", System.Text.Json.JsonSerializer.Serialize(await Session(), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));

            var result = await Book(previewKey: key);

            Assert.Equal(BookingStatus.PaymentRequired, result.Status);
            // The page is the sandbox's, paid into the practice account, and says what it is
            Assert.Empty(gateway.Checkouts);
            var page = Assert.Single(sandbox!.Checkouts);
            Assert.Equal((FakePaymentGateway.PracticeAccount, true), (page.AccountId, page.Test));
            Assert.StartsWith(NewCheckout.TestPrefix, page.ShownTitle);
            Assert.Equal(FakePaymentGateway.Url($"{FakePaymentGateway.SandboxPrefix}1"), result.Payment!.PaymentUrl);

            var record = await host.OtherContext().SessionBookings.SingleAsync();
            Assert.Equal((SessionBookingStatuses.PendingPayment, 10000, true), (record.Status, record.DepositCents!.Value, record.IsTest));
            var payment = await host.OtherContext().BookingPayments.SingleAsync();
            Assert.Equal((true, false, $"{FakePaymentGateway.SandboxPrefix}1"), (payment.IsTest, payment.IsLive, payment.CheckoutSessionId));
            // The owner's calendar says so too
            Assert.StartsWith(BookingEvents.TestPrefix, Assert.Single(calendar.Events.Values).Summary);

            // Paying confirms it like any other, and it is asked about in the sandbox
            PayTest();
            var status = await Status(TestToken());
            Assert.Equal((PublicBookingStates.Confirmed, true), (status.State, status.IsTest));
            var confirmed = Assert.Single(calendar.Events.Values);
            Assert.StartsWith(BookingEvents.TestPrefix, confirmed.Summary);
            Assert.StartsWith(BookingEvents.TestLine, confirmed.Description);

            // Every email about it says it is a test, to the client and to the owner
            Assert.NotEmpty(sent);
            Assert.All(sent, e =>
            {
                Assert.StartsWith(TestMarks.SubjectPrefix, e.Subject);
                Assert.StartsWith(TestMarks.BookingLine, e.TextBody);
                Assert.Contains(TestMarks.BookingLine, e.HtmlBody);
            });
        }

        [Fact]
        public async Task With_no_sandbox_set_up_the_key_opens_nothing_and_no_real_card_is_ever_charged_for_a_test()
        {
            NotLive();
            sandbox = null;
            var key = PreviewKey();

            Assert.Null((await Session(key)).DepositCents);
            var result = await Book(previewKey: key);

            Assert.Equal(BookingStatus.Booked, result.Status);
            Assert.Empty(gateway.Checkouts);
            Assert.False((await host.OtherContext().SessionBookings.SingleAsync()).IsTest);
        }

        [Theory]
        [InlineData("sk_live_abc", false)]
        [InlineData("rk_live_abc", false)]
        [InlineData("sk_test_abc", true)]
        [InlineData(" rk_test_abc ", true)]
        [InlineData("", false)]
        [InlineData("test", false)]
        public void Only_a_sandbox_key_is_ever_used_as_the_sandbox(string key, bool safe)
        {
            var settings = new StripeSettings { SecretKey = "sk_live_real", SandboxSecretKey = key, SandboxAccountId = "acct_practice", AdminAppUrl = "https://manage.example.com" };

            Assert.Equal(safe, settings.SandboxKeyIsSafe);
            var doors = new StripePaymentGateways(new FakePaymentGateway { IsLive = true }, Options.Create(settings), NullLogger<StripePaymentGateways>.Instance);
            Assert.Equal(safe, doors.Sandbox != null);
            if (safe)
            {
                Assert.False(doors.Sandbox!.IsLive);
            }
        }

        [Fact]
        public void A_platform_whose_own_key_is_a_sandbox_key_is_its_own_sandbox_and_one_on_a_live_key_never_is()
        {
            var none = Options.Create(new StripeSettings { SecretKey = "sk_test_x", AdminAppUrl = "https://manage.example.com" });
            var practice = new FakePaymentGateway();

            Assert.Same(practice, new StripePaymentGateways(practice, none, NullLogger<StripePaymentGateways>.Instance).Sandbox);
            Assert.Null(new StripePaymentGateways(new FakePaymentGateway { IsLive = true }, none, NullLogger<StripePaymentGateways>.Instance).Sandbox);
            Assert.Null(new StripePaymentGateways(new FakePaymentGateway { IsConfigured = false }, none, NullLogger<StripePaymentGateways>.Instance).Sandbox);
        }

        [Fact]
        public async Task A_test_booking_is_left_out_of_what_the_owner_counts_and_can_be_removed_with_its_calendar_event()
        {
            NotLive();
            await Book(previewKey: PreviewKey());
            PayTest();
            await Status(TestToken());
            // A real one beside it, at another time
            var real = Row(TestHost.Tenant.Id!, SessionBookingStatuses.Confirmed, null, clock.Now);
            host.Context.SessionBookings.Add(real);
            await host.Context.SaveChangesAsync();

            var list = await Bookings();
            Assert.Equal(1, list.Tests);
            Assert.True(list.Bookings.Single(b => b.Details!.IsTest).Details!.IsTest);

            var built = Services(host.Context);
            var removed = await new RemoveTestBookingsCommandHandler(new TestCleanup(host.Context, built.Connections, NullLogger<TestCleanup>.Instance, calendar))
                .Handle(new RemoveTestBookingsCommand(), default);

            Assert.Equal((1, 0, 0), (removed.Bookings, removed.Stays, removed.Invoices));
            Assert.Empty(calendar.Events);
            Assert.Equal(real.SessionBookingId, (await host.OtherContext().SessionBookings.SingleAsync()).SessionBookingId);
            Assert.Empty(await host.OtherContext().BookingPayments.ToListAsync());
            Assert.Equal(0, (await Bookings()).Tests);
        }

        [Fact]
        public async Task Removing_tests_closes_a_page_still_open_in_the_sandbox_and_touches_nothing_of_another_sites()
        {
            NotLive();
            await Book(previewKey: PreviewKey());

            // Another site's test booking, in the same database
            var (other, accessor) = host.AsTenant(new ElysianTenantInfo { Id = "tenant-2", Identifier = "other" });
            other.SessionBookings.Add(new SessionBooking
            {
                SessionBookingId = Guid.NewGuid(), ProductId = 1, SessionSlug = "s", SessionName = "S", DurationMinutes = 60, Start = start.AddDays(1),
                End = start.AddDays(1).AddHours(1), ClientName = "C", ClientEmail = "c@example.com", Status = SessionBookingStatuses.Confirmed,
                CalendarEventId = "theirs", IsTest = true,
            });
            await other.SaveChangesAsync();

            var removed = await new RemoveTestBookingsCommandHandler(new TestCleanup(host.Context, Services(host.Context).Connections, NullLogger<TestCleanup>.Instance, calendar))
                .Handle(new RemoveTestBookingsCommand(), default);

            Assert.Equal(1, removed.Bookings);
            Assert.Equal([$"{FakePaymentGateway.SandboxPrefix}1"], sandbox!.Expired);
            Assert.Empty(gateway.Expired);
            Assert.Single(await other.SessionBookings.ToListAsync());
            _ = accessor;
        }

        [Theory]
        [InlineData("not-a-key")]
        [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
        [InlineData("")]
        public async Task Anything_but_the_sites_own_key_is_a_visitor_like_any_other(string key)
        {
            NotLive();
            PreviewKey();

            Assert.Null((await Session(key)).DepositCents);
            var result = await Book(previewKey: key);

            Assert.Equal(BookingStatus.Booked, result.Status);
            Assert.Empty(gateway.Checkouts);
            Assert.Empty(sandbox!.Checkouts);
            Assert.False((await host.OtherContext().SessionBookings.SingleAsync()).IsTest);
        }

        [Fact]
        public async Task A_key_opens_nothing_on_a_site_with_no_link_or_one_not_offered_payments()
        {
            NotLive();
            var key = BookingLinkTokens.New();
            Assert.Null((await Session(key)).DepositCents);

            key = PreviewKey();
            stripe.Tenants = "someone-else";
            Assert.Null((await Session(key)).DepositCents);
        }

        [Fact]
        public async Task A_live_sites_booking_is_real_even_with_the_key_and_is_charged_on_its_own_account()
        {
            var key = PreviewKey();
            // The page isn't told it is a test either: a tab left open from before the site went live says nothing of the kind
            Assert.False((await Session(key)).IsTest);

            await Book(previewKey: key);

            Assert.False((await host.OtherContext().SessionBookings.SingleAsync()).IsTest);
            var page = Assert.Single(gateway.Checkouts);
            Assert.Equal(("acct_1", false), (page.AccountId, page.Test));
            Assert.Empty(sandbox!.Checkouts);
            Assert.False((await host.OtherContext().BookingPayments.SingleAsync()).IsTest);
        }

        [Fact]
        public async Task A_test_booking_made_before_going_live_is_still_settled_in_the_sandbox_afterwards()
        {
            NotLive();
            await Book(previewKey: PreviewKey());
            var token = TestToken();

            // The platform's people switch the site to live while the page is still open
            asSite = null;
            PayTest();

            Assert.Equal(PublicBookingStates.Confirmed, (await Status(token)).State);
            Assert.Empty(gateway.Checkouts);
            var payment = await host.OtherContext().BookingPayments.SingleAsync();
            Assert.Equal((BookingPaymentStatuses.Paid, true), (payment.Status, payment.IsTest));
        }

        [Fact]
        public async Task A_preview_request_is_the_owners_to_approve_before_the_site_is_live()
        {
            NotLive();
            ApprovalFirst();
            AddSite();

            await Book(previewKey: PreviewKey());
            sent.Clear();

            var record = await host.OtherContext().SessionBookings.SingleAsync();
            Assert.True(record.IsTest);
            var listed = Assert.Single((await Bookings()).Bookings);
            Assert.True(listed.CanApprove);
            Assert.True(listed.CanDecline);
            Assert.True(listed.Details!.IsTest);

            // It is sent a link, marked as a test, and paid in the sandbox
            var result = await Approve(record.SessionBookingId);
            Assert.Equal(SessionBookingStatuses.AwaitingDeposit, result.Status);
            var link = Assert.Single(sent);
            Assert.Contains("?pay=", link.TextBody);
            Assert.StartsWith(TestMarks.SubjectPrefix, link.Subject);
            Assert.Equal(FakePaymentGateway.Url($"{FakePaymentGateway.SandboxPrefix}1"), (await StartPayment(PayToken())).PaymentUrl);
            Assert.Empty(gateway.Checkouts);
            Assert.True(Assert.Single(sandbox!.Checkouts).Test);
        }

        [Fact]
        public async Task A_visitors_request_on_a_site_that_is_not_live_cannot_be_sent_a_link_to_pay()
        {
            NotLive();
            ApprovalFirst();
            AddSite();
            PreviewKey();

            await Book();
            sent.Clear();

            var record = await host.OtherContext().SessionBookings.SingleAsync();
            Assert.False(record.IsTest);
            var listed = Assert.Single((await Bookings()).Bookings);
            Assert.False(listed.CanApprove);
            Assert.False(listed.CanDecline);
            Assert.False(listed.CanMarkPaid);
            Assert.False(listed.Details!.IsTest);

            await Assert.ThrowsAsync<CustomValidationException>(() => Approve(record.SessionBookingId));
            Assert.Empty(sent);
        }

        [Fact]
        public async Task Making_a_preview_link_keeps_only_the_keys_hash_and_a_new_link_ends_the_old_one()
        {
            NotLive();
            AddSite();

            var first = await PreviewLink();
            var prefix = $"https://{Site}/booking?paypreview=";
            Assert.StartsWith(prefix, first.Url);
            var firstKey = first.Url[prefix.Length..];
            Assert.True(BookingLinkTokens.IsWellFormed(firstKey));
            Assert.DoesNotContain(firstKey, first.ToString());

            var stored = await StoredPreviewHash();
            Assert.Equal(BookingLinkTokens.Hash(firstKey), stored);
            booking.PaymentsPreviewKeyHash = stored;
            Assert.Equal(10000, (await Session(firstKey)).DepositCents);
            Assert.True(DepositSettingsModel.From(booking, live: false).HasPreviewLink);

            var secondKey = (await PreviewLink()).Url[prefix.Length..];
            booking.PaymentsPreviewKeyHash = await StoredPreviewHash();
            Assert.Null((await Session(firstKey)).DepositCents);
            Assert.Equal(10000, (await Session(secondKey)).DepositCents);
        }

        [Fact]
        public async Task A_preview_link_needs_a_site_that_is_offered_payments_and_has_an_address()
        {
            NotLive();
            // No address on record
            await Assert.ThrowsAsync<CustomValidationException>(PreviewLink);

            AddSite();
            stripe.Tenants = "someone-else";
            await Assert.ThrowsAsync<CustomValidationException>(PreviewLink);
            Assert.Empty(await host.OtherContext().TenantSettings.ToListAsync());
        }

        [Fact]
        public async Task A_test_link_is_not_made_for_a_live_site_or_where_there_is_no_sandbox()
        {
            AddSite();
            var live = await Assert.ThrowsAsync<CustomValidationException>(PreviewLink);
            Assert.Contains(CreatePaymentsPreviewLinkCommandHandler.IsLive, live.Errors.SelectMany(e => e.Value));

            NotLive();
            sandbox = null;
            var none = await Assert.ThrowsAsync<CustomValidationException>(PreviewLink);
            Assert.Contains(CreatePaymentsPreviewLinkCommandHandler.NoSandbox, none.Errors.SelectMany(e => e.Value));
            Assert.Empty(await host.OtherContext().TenantSettings.ToListAsync());
        }

        /// <summary>The token Stripe's sandbox would send the client back with</summary>
        private string TestToken() => sandbox!.Checkouts[^1].SuccessUrl.Split("?paid=")[1];

        private void PayTest() => sandbox!.CheckoutStates[$"{FakePaymentGateway.SandboxPrefix}{sandbox.Checkouts.Count}"] = CheckoutStatus.Paid;

        /// <summary>Offered payments, with its account ready and deposits switched on, and its payments in sandbox</summary>
        private void NotLive() => asSite = TestHost.InSandbox();

        /// <summary>Gives the site a preview link and returns its key</summary>
        private string PreviewKey()
        {
            var key = BookingLinkTokens.New();
            booking.PaymentsPreviewKeyHash = BookingLinkTokens.Hash(key);
            return key;
        }

        private Task<PaymentsPreviewLinkModel> PreviewLink() =>
            new CreatePaymentsPreviewLinkCommandHandler(host.Context, cache, Services(host.Context).Connections, host.TenantAccessor)
                .Handle(new CreatePaymentsPreviewLinkCommand(), default);

        private async Task<string?> StoredPreviewHash()
        {
            var stored = await host.OtherContext().TenantSettings.SingleAsync(s => s.Section == BookingSettings.SectionName);
            return (string?)JObject.Parse(stored.Json)[nameof(BookingSettings.PaymentsPreviewKeyHash)];
        }
    }
}
