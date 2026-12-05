using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Booking.Commands;
using Elysian.Application.Features.Contact;
using Elysian.Application.Features.Contact.Commands;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Elysian.Tests.Contact
{
    /// <summary>
    /// The Instagram or Facebook a visitor may give on a contact or booking form
    /// </summary>
    public class SocialHandleTests
    {
        private static readonly DateTimeOffset Start = new(2026, 12, 12, 15, 0, 0, TimeSpan.Zero);

        // ---- Contact form

        [Fact]
        public async Task An_inquiry_shows_the_owner_the_handle_the_visitor_gave()
        {
            var email = await SendContactAsync("  @sam.rivera  ");

            Assert.Contains("\nInstagram or Facebook: @sam.rivera\n", email.TextBody);
            Assert.Contains("<tr><td><strong>Instagram or Facebook</strong></td><td>@sam.rivera</td></tr>", email.HtmlBody);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public async Task An_inquiry_without_a_handle_arrives_exactly_as_it_did_before(string? handle)
        {
            var email = await SendContactAsync(handle);

            Assert.DoesNotContain("Instagram or Facebook", email.TextBody);
            Assert.DoesNotContain("Instagram or Facebook", email.HtmlBody);
            Assert.Contains("Heard about us: Not provided\n\nAre you free in June?", email.TextBody);
        }

        [Fact]
        public async Task A_handle_cannot_put_markup_in_the_owners_email()
        {
            var email = await SendContactAsync("<a href=\"https://evil.example\">me</a>");

            Assert.DoesNotContain("<a href", email.HtmlBody);
            Assert.Contains("&lt;a href=&quot;https://evil.example&quot;&gt;me&lt;/a&gt;", email.HtmlBody);
        }

        [Fact]
        public void A_contact_handle_longer_than_a_hundred_characters_is_refused_by_name()
        {
            var validator = new SendContactMessageCommandValidator();

            Assert.True(validator.Validate(Contact(new string('a', SocialHandles.MaxLength))).IsValid);
            Assert.True(validator.Validate(Contact(null)).IsValid);
            var result = validator.Validate(Contact(new string('a', SocialHandles.MaxLength + 1)));
            var error = Assert.Single(result.Errors);
            Assert.Equal(nameof(SendContactMessageCommand.SocialHandle), error.PropertyName);
            Assert.Equal(SocialHandles.TooLongMessage, error.ErrorMessage);
        }

        [Fact]
        public void A_contact_message_being_logged_never_prints_the_handle() =>
            Assert.DoesNotContain("sam.rivera", Contact("@sam.rivera").ToString());

        // ---- Booking

        [Fact]
        public void A_booking_handle_longer_than_a_hundred_characters_is_refused_by_name()
        {
            var validator = new CreateBookingCommandValidator();

            Assert.True(validator.Validate(Booking(new string('a', SocialHandles.MaxLength))).IsValid);
            var error = Assert.Single(validator.Validate(Booking(new string('a', SocialHandles.MaxLength + 1))).Errors);
            Assert.Equal(nameof(CreateBookingCommand.SocialHandle), error.PropertyName);
            Assert.Equal(SocialHandles.TooLongMessage, error.ErrorMessage);
        }

        [Fact]
        public void A_booking_being_logged_never_prints_the_handle() =>
            Assert.DoesNotContain("dana.castillo", Booking("@dana.castillo").ToString());

        [Fact]
        public void The_calendar_event_names_the_handle_only_when_one_was_given()
        {
            var with = Description("@dana.castillo");
            var without = Description(null);

            Assert.Contains("Heard about us: Instagram" + Environment.NewLine + "Instagram or Facebook: @dana.castillo" + Environment.NewLine, with);
            Assert.DoesNotContain("Instagram or Facebook", without);
            Assert.Equal(without, with.Replace("Instagram or Facebook: @dana.castillo" + Environment.NewLine, ""));
        }

        [Fact]
        public void Both_emails_to_the_photographer_show_the_handle_and_the_client_never_sees_it()
        {
            var details = Details("@dana.castillo");
            var settings = new BookingSettings();
            var zone = TimeZoneInfo.Utc;

            var request = BookingEmails.ToOwner(details, zone, null, "owner@example.com", settings);
            var paid = BookingEmails.ToOwnerPaid(details, 10000, zone, null, "owner@example.com", settings);
            var client = BookingEmails.ToClient(details, zone, settings);

            foreach (var email in new[] { request, paid })
            {
                Assert.Contains("Instagram or Facebook: @dana.castillo", email.TextBody);
                Assert.Contains("<td><strong>Instagram or Facebook</strong></td><td>@dana.castillo</td>", email.HtmlBody);
            }
            Assert.DoesNotContain("dana.castillo", client.TextBody);
            Assert.DoesNotContain("dana.castillo", client.HtmlBody);
        }

        [Fact]
        public void A_booking_without_a_handle_emails_the_photographer_exactly_as_before()
        {
            var settings = new BookingSettings();
            var zone = TimeZoneInfo.Utc;

            var request = BookingEmails.ToOwner(Details(null), zone, null, "owner@example.com", settings);
            var paid = BookingEmails.ToOwnerPaid(Details(null), 10000, zone, null, "owner@example.com", settings);

            Assert.DoesNotContain("Instagram or Facebook", request.TextBody + request.HtmlBody + paid.TextBody + paid.HtmlBody);
        }

        private static SendContactMessageCommand Contact(string? handle) =>
            new("Sam Rivera", "sam@example.com", null, "Senior", "Are you free in June?", "token", null, SocialHandle: handle);

        private static CreateBookingCommand Booking(string? handle) =>
            new(Start, "Dana Castillo", "dana@example.com", null, null, true, null, "token", null, SocialHandle: handle);

        private static string Description(string? handle) =>
            BookingEvents.Description("Family Session", 60, 400m, false, BookingEvents.RequestedStatus,
                "Dana Castillo", "dana@example.com", null, "Instagram", "Our first family photos", null, handle);

        private static BookingEmails.Details Details(string? handle) =>
            new("Family Session", 60, 400m, false, "Seaside Park", Start, "Dana Castillo", "dana@example.com", null,
                "Our first family photos", "Instagram", "4F7K-2M9Q", handle);

        private static async Task<OutgoingEmail> SendContactAsync(string? handle)
        {
            var human = new Mock<IHumanVerificationService>();
            human.Setup(h => h.VerifyAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

            OutgoingEmail? sent = null;
            var email = new Mock<IEmailService>();
            email.Setup(s => s.SendAsync(It.IsAny<OutgoingEmail>(), It.IsAny<CancellationToken>()))
                .Callback<OutgoingEmail, CancellationToken>((outgoing, _) => sent = outgoing)
                .ReturnsAsync((string?)null);

            await new SendContactMessageCommandHandler(human.Object, email.Object, new FixedSettings(new ResendSettings { ToEmailAddress = "owner@example.com" }),
                    NullLogger<SendContactMessageCommandHandler>.Instance)
                .Handle(Contact(handle), CancellationToken.None);

            return sent!;
        }

        private sealed class FixedSettings(ResendSettings value) : ITenantSettings<ResendSettings>
        {
            public ResendSettings Value => value;
        }
    }
}
