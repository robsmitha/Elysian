using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking.Models;
using Elysian.Application.Features.Payments;
using Elysian.Domain.Constants;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;

namespace Elysian.Tests.Payments
{
    /// <summary>
    /// A site that is offered payments but isn't live yet: its visitors see and get what they always did,
    /// whatever its owner has set, and only a visitor holding the site's preview key is asked for a deposit.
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
            Assert.False(record.IsPreview);
            // The emails are the ones a site without deposits sends
            Assert.Contains("collect your deposit", sent[0].TextBody);
            Assert.DoesNotContain("couldn't be taken online", sent[1].TextBody);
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
        public async Task The_preview_key_shows_the_deposit_and_takes_it_on_a_site_that_is_not_live()
        {
            NotLive();
            var key = PreviewKey();

            Assert.Equal(10000, (await Session(key)).DepositCents);
            Assert.Equal(BookingDepositModes.Required, (await Session(key)).DepositMode);

            var result = await Book(previewKey: key);

            Assert.Equal(BookingStatus.PaymentRequired, result.Status);
            Assert.Single(gateway.Checkouts);
            var record = await host.OtherContext().SessionBookings.SingleAsync();
            Assert.Equal((SessionBookingStatuses.PendingPayment, 10000, true), (record.Status, record.DepositCents!.Value, record.IsPreview));

            // Paying confirms it like any other
            Pay();
            Assert.Equal(PublicBookingStates.Confirmed, (await Status()).State);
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
            Assert.False((await host.OtherContext().SessionBookings.SingleAsync()).IsPreview);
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
        public async Task A_live_sites_booking_is_not_a_preview_even_with_the_key()
        {
            var key = PreviewKey();

            await Book(previewKey: key);

            Assert.False((await host.OtherContext().SessionBookings.SingleAsync()).IsPreview);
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
            Assert.True(record.IsPreview);
            var listed = Assert.Single((await Bookings()).Bookings);
            Assert.True(listed.CanApprove);
            Assert.True(listed.CanDecline);
            Assert.True(listed.Details!.IsPreview);

            // It is sent a link and paid like any other
            var result = await Approve(record.SessionBookingId);
            Assert.Equal(SessionBookingStatuses.AwaitingDeposit, result.Status);
            Assert.Contains("?pay=", Assert.Single(sent).TextBody);
            Assert.Equal(FakePaymentGateway.Url("cs_test_1"), (await StartPayment(PayToken())).PaymentUrl);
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
            Assert.False(record.IsPreview);
            var listed = Assert.Single((await Bookings()).Bookings);
            Assert.False(listed.CanApprove);
            Assert.False(listed.CanDecline);
            Assert.False(listed.CanMarkPaid);
            Assert.False(listed.Details!.IsPreview);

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

        /// <summary>Offered payments, with its account ready and deposits switched on, and not yet live</summary>
        private void NotLive() => stripe.LiveTenants = "someone-else";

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
