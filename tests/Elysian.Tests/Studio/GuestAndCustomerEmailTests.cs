using Elysian.Application.Exceptions;
using Elysian.Application.Features.Studio;
using Elysian.Application.Features.Studio.Commands;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Services;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.RichText;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Elysian.Tests.Studio
{
    /// <summary>
    /// The automatic emails of a stay's site and a shop's: what each kind is offered, when each goes, which of
    /// two goes, and that a photographer's are as they always were.
    /// </summary>
    public class GuestAndCustomerEmailTests : IDisposable
    {
        private const string NewYork = "America/New_York";
        private static readonly DateTimeOffset Start = new(2026, 12, 1, 15, 0, 0, TimeSpan.Zero);

        private readonly TestHost host;
        private readonly List<OutgoingEmail> sent = [];
        private readonly HashSet<string> active = [ModuleNames.Studio, ModuleNames.Shop, ModuleNames.Services];
        private readonly Guid cabin = Guid.NewGuid();
        private readonly Guid loft = Guid.NewGuid();
        private DateTimeOffset now = Start;
        private string? platform = PlatformNames.Stays;

        public GuestAndCustomerEmailTests() => host = new TestHost(clock: Clock());

        public void Dispose() => host.Dispose();

        // ---- What each kind is offered

        [Theory]
        [InlineData(null)]
        [InlineData(PlatformNames.Photography)]
        [InlineData(PlatformNames.Personal)]
        public async Task A_photographers_site_has_exactly_what_it_had(string? kind)
        {
            platform = kind;
            var model = await Steps();

            Assert.Equal(["inquiry-received", "session-before", "session-after", "contract-unsigned", "payment-due", "payment-late", "choices-due"], model.Triggers.Select(t => t.Key));
            Assert.Equal(["Thanks for getting in touch", "Your {{session_name}} is a week away", "See you tomorrow"], StudioEmails.Defaults.Take(3).Select(d => d.Subject));
            Assert.Equal(8, model.Steps.Count);
            Assert.All(model.Triggers, t => Assert.DoesNotContain(t.Tags, tag => tag.StartsWith("guest_", StringComparison.Ordinal) || tag.StartsWith("customer_", StringComparison.Ordinal)));
            Assert.Null(model.Properties);
            Assert.Null(model.Starts);
        }

        [Fact]
        public async Task A_stays_site_starts_with_its_own_emails_all_off_and_nothing_about_sessions()
        {
            var model = await Steps();

            Assert.Equal(["inquiry-received", "stay-before", "stay-checkout", "stay-after", "contract-unsigned"], model.Triggers.Select(t => t.Key));
            Assert.Equal(["inquiry-received", "stay-before", "stay-checkout", "stay-after", "contract-unsigned"], model.Steps.Select(s => s.Trigger));
            Assert.DoesNotContain("contract", model.Triggers[^1].Label, StringComparison.OrdinalIgnoreCase);
            Assert.All(model.Steps, s => Assert.False(s.Enabled));
            Assert.All(model.Steps, s => Assert.Empty(StudioEmails.Problems(s.Trigger, s.Days, s.Subject, s.Message, PlatformNames.Stays)));
            Assert.Equal(5, model.Starts!.Count);
            Assert.Equal(5, (await Steps()).Steps.Count);
            Assert.DoesNotContain("client", string.Join(" ", StudioEmails.DefaultsFor(PlatformNames.Stays).Select(d => d.Subject + d.Message)), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("client", string.Join(" ", StudioEmails.DefaultsFor(PlatformNames.Shop).Select(d => d.Subject + d.Message)), StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task A_shop_is_offered_what_it_sells()
        {
            platform = PlatformNames.Shop;
            Assert.Equal(["inquiry-received", "order-after", "appointment-before", "appointment-after", "payment-due", "payment-late"], (await Steps()).Steps.Select(s => s.Trigger));

            active.Remove(ModuleNames.Services);
            var orders = await Steps();
            Assert.Equal(["inquiry-received", "order-after", "payment-due", "payment-late"], orders.Triggers.Select(t => t.Key));
            Assert.Equal(["inquiry-received", "order-after", "payment-due", "payment-late"], orders.Steps.Select(s => s.Trigger));
            Assert.Equal(EmailStepReads.NotOffered, (await Assert.ThrowsAsync<ConflictException>(() => Save(EmailTriggers.AppointmentBefore, 2))).Message);

            // Only a website: the contact form, and the invoices it can still send
            active.Remove(ModuleNames.Shop);
            Assert.Equal(["inquiry-received", "payment-due", "payment-late"], (await Steps()).Triggers.Select(t => t.Key));
        }

        [Fact]
        public async Task An_email_for_another_kind_of_site_is_refused()
        {
            var problems = StudioEmails.Problems(EmailTriggers.SessionBefore, 1, "s", Docs.Words("m"), PlatformNames.Stays);
            Assert.Contains("trigger", problems.Keys);
            Assert.Contains("trigger", StudioEmails.Problems(EmailTriggers.StayBefore, 1, "s", Docs.Words("m")).Keys);
            Assert.Contains("trigger", StudioEmails.Problems(EmailTriggers.StayBefore, 1, "s", Docs.Words("m"), PlatformNames.Shop).Keys);
            await Assert.ThrowsAsync<ConflictException>(() => Save(EmailTriggers.SessionBefore, 1));

            Assert.Equal("Choose from 2 to 365 days.", StudioEmails.Problems(EmailTriggers.AppointmentBefore, 1, "s", Docs.Words("m"), PlatformNames.Shop)["days"]);
            Assert.Equal("Choose from 1 to 365 days.", StudioEmails.Problems(EmailTriggers.StayCheckout, 0, "s", Docs.Words("m"), PlatformNames.Stays)["days"]);
        }

        [Fact]
        public async Task An_email_with_a_line_left_to_write_can_be_kept_and_not_turned_on()
        {
            var arrival = (await Steps()).Steps.Single(s => s.Trigger == EmailTriggers.StayBefore);

            Assert.Empty(StudioEmails.Problems(arrival.Trigger, arrival.Days, arrival.Subject, arrival.Message, PlatformNames.Stays, enabled: false));
            var problem = StudioEmails.Problems(arrival.Trigger, arrival.Days, arrival.Subject, arrival.Message, PlatformNames.Stays, enabled: true)["message"];
            Assert.Contains("[Add how to find it, where to park and how to get in.]", problem);
            // Taking only the brackets off leaves it unwritten
            Assert.Contains("message", StudioEmails.Problems(arrival.Trigger, 3, "s", Docs.Words("Add how to find it, where to park and how to get in."), PlatformNames.Stays, true).Keys);
            Assert.Empty(StudioEmails.Problems(arrival.Trigger, 3, "s", Docs.Words("Park by the barn [on the left]."), PlatformNames.Stays, true));
        }

        [Fact]
        public async Task A_site_that_opened_the_page_before_gets_its_own_emails_once_and_keeps_its_reply()
        {
            platform = PlatformNames.Photography;
            await Steps();
            var reply = await host.Context.EmailSteps.SingleAsync(s => s.Trigger == EmailTriggers.InquiryReceived);
            reply.Subject = "Hello {{client_name}}";
            reply.Enabled = true;
            reply.EnabledAt = now;
            await host.Context.SaveChangesAsync();

            platform = PlatformNames.Shop;
            var model = await Steps();

            Assert.Equal(["inquiry-received", "order-after", "appointment-before", "appointment-after", "payment-due", "payment-late"], model.Steps.Select(s => s.Trigger));
            var kept = model.Steps[0];
            Assert.Equal((reply.StepId, "Hello {{customer_name}}", true), (kept.StepId, kept.Subject, kept.Enabled));
            Assert.DoesNotContain("client_name", kept.Message!.Value.GetRawText());
            Assert.Contains("customer_name", kept.Message!.Value.GetRawText());

            // Once: an email the owner then deletes stays deleted
            await new DeleteEmailStepCommandHandler(host.Context, Resend(), emailSite: Site()).Handle(new DeleteEmailStepCommand(model.Steps[1].StepId), default);
            Assert.Equal(5, (await Steps()).Steps.Count);
        }

        // ---- A stay

        [Fact]
        public async Task Before_check_in_goes_at_ten_on_the_propertys_own_clock_with_its_details()
        {
            Properties(zone: "Pacific/Honolulu");
            Stay(new(2026, 12, 20), new(2026, 12, 24));
            await Save(EmailTriggers.StayBefore, 3, "{{property_name}}", "Hi {{guest_name}} / {{guest_full_name}}. In: {{check_in}}. Out: {{check_out}}. {{nights}}. {{site_name}}");
            await Sweep();

            // 10 am in Hawaii is 20:00 UTC
            Assert.Equal(new DateTimeOffset(2026, 12, 17, 20, 0, 0, TimeSpan.Zero), (await host.Context.StudioEmails.SingleAsync()).DueAt);
            now = new(2026, 12, 17, 19, 59, 0, TimeSpan.Zero);
            await Sweep();
            Assert.Empty(sent);
            now = new(2026, 12, 17, 20, 1, 0, TimeSpan.Zero);
            await Sweep();
            await Sweep();

            var email = Assert.Single(sent);
            Assert.Equal(("ana@example.com", "The Lake Cabin"), (email.To, email.Subject));
            Assert.Contains("Hi Ana / Ana Reyes. In: Sunday, December 20, 2026 from 3:00 PM. Out: Thursday, December 24, 2026 by 11:00 AM. 4 nights. Test App", email.TextBody);
        }

        [Fact]
        public async Task A_stay_booked_late_gets_only_the_nearest_email_at_once_and_none_after_check_in()
        {
            Properties();
            await Save(EmailTriggers.StayBefore, 7, "seven");
            await Save(EmailTriggers.StayBefore, 3, "three");
            await Save(EmailTriggers.StayBefore, 1, "one");
            now = At(18, 12);
            Stay(new(2026, 12, 20), new(2026, 12, 22));
            await Sweep();
            Assert.Equal(["three"], sent.Select(e => e.Subject));
            now = At(19, 10, 5);
            await Sweep();
            Assert.Equal(["three", "one"], sent.Select(e => e.Subject));

            // Booked after the time for checking in had come
            now = At(26, 16);
            Stay(new(2026, 12, 26), new(2026, 12, 28), mail: "ben@example.com");
            await Sweep();
            Assert.DoesNotContain(sent, e => e.To == "ben@example.com");
        }

        [Fact]
        public async Task A_late_nights_email_waits_for_the_morning_only_while_it_is_still_of_use()
        {
            Properties();
            await Save(EmailTriggers.StayBefore, 1, "directions");
            now = At(19, 23);
            Stay(new(2026, 12, 20), new(2026, 12, 22));
            await Sweep();
            Assert.Empty(sent);
            now = At(20, 9, 1);
            await Sweep();
            Assert.Single(sent);
        }

        [Fact]
        public async Task Before_checkout_waits_until_the_guest_of_a_one_night_stay_has_arrived()
        {
            Properties();
            await Save(EmailTriggers.StayCheckout, 1, "leaving");
            Stay(new(2026, 12, 20), new(2026, 12, 21));
            await Sweep();
            Assert.Equal(At(20, 15), (await host.Context.StudioEmails.SingleAsync()).DueAt.ToUniversalTime());
            now = At(20, 15, 1);
            await Sweep();
            Assert.Single(sent);
        }

        [Fact]
        public async Task After_checkout_goes_once_the_guest_has_left_and_never_about_a_stay_over_before_it_was_on()
        {
            Properties();
            Stay(new(2026, 11, 20), new(2026, 11, 30), mail: "past@example.com", booked: Start.AddDays(-40));
            await Save(EmailTriggers.StayAfter, 0, "bye");
            Stay(new(2026, 12, 3), new(2026, 12, 5));
            await Sweep();
            Assert.Empty(sent);
            now = At(5, 10, 30);
            await Sweep();
            Assert.Empty(sent);
            now = At(5, 11, 1);
            await Sweep();
            Assert.Equal("ana@example.com", Assert.Single(sent).To);
        }

        [Fact]
        public async Task The_day_the_clocks_change_is_still_ten_in_the_morning()
        {
            Properties();
            await Save(EmailTriggers.StayBefore, 1, "s");
            Stay(new(2027, 3, 15), new(2027, 3, 18)); // clocks go forward on Sunday the 14th
            await Sweep();
            Assert.Equal(new DateTimeOffset(2027, 3, 14, 14, 0, 0, TimeSpan.Zero), (await host.Context.StudioEmails.SingleAsync()).DueAt);
        }

        [Theory]
        [InlineData("cancelled")]
        [InlineData("test")]
        [InlineData("noemail")]
        [InlineData("refunded")]
        [InlineData("requested")]
        public async Task Nobody_is_written_to_about_a_stay_that_does_not_stand(string how)
        {
            Properties();
            await Save(EmailTriggers.StayBefore, 1, "s");
            var stay = Stay(new(2026, 12, 20), new(2026, 12, 22));
            stay.Status = how == "cancelled" ? StayBookingStatuses.Cancelled : how == "requested" ? StayBookingStatuses.Requested : stay.Status;
            stay.IsTest = how == "test";
            stay.GuestEmail = how == "noemail" ? null : stay.GuestEmail;
            stay.PaidCents = 100;
            stay.RefundedCents = how == "refunded" ? 100 : null;
            await host.Context.SaveChangesAsync();

            now = At(19, 10, 1);
            Assert.Equal("planned 0; nothing due", await Sweep());
        }

        [Fact]
        public async Task A_stay_cancelled_or_moved_after_its_email_was_planned()
        {
            Properties();
            await Save(EmailTriggers.StayBefore, 1, "s");
            var stay = Stay(new(2026, 12, 20), new(2026, 12, 22));
            var gone = Stay(new(2026, 12, 20), new(2026, 12, 22), loft, "ben@example.com");
            await Sweep();
            stay.CheckIn = new(2026, 12, 24);
            stay.CheckOut = new(2026, 12, 26);
            gone.Status = StayBookingStatuses.Cancelled;
            await host.Context.SaveChangesAsync();
            now = At(19, 10, 1);
            await Sweep();
            Assert.Empty(sent);
            now = At(23, 10, 1);
            await Sweep();
            Assert.Equal("ana@example.com", Assert.Single(sent).To);
        }

        [Fact]
        public async Task A_property_with_an_email_of_its_own_gets_that_one_and_not_the_general_one()
        {
            Properties();
            await Save(EmailTriggers.StayBefore, 1, "general");
            Stay(new(2026, 12, 20), new(2026, 12, 22));
            Stay(new(2026, 12, 20), new(2026, 12, 22), loft, "ben@example.com");
            await Sweep();                                             // the general one is planned for both
            now = Start.AddHours(1);
            await Save(EmailTriggers.StayBefore, 1, "the loft's", property: loft);
            now = At(19, 10, 1);
            await Sweep();

            Assert.Equal(["ana@example.com general", "ben@example.com the loft's"], sent.Select(e => $"{e.To} {e.Subject}").Order());
            Assert.Equal(StudioEmailReasons.PropertyHasItsOwn, (await host.Context.StudioEmails.SingleAsync(e => e.Status == StudioEmailStatuses.Skipped)).Note);
        }

        [Fact]
        public async Task A_propertys_own_email_that_is_off_leaves_the_general_one_to_go()
        {
            Properties();
            await Save(EmailTriggers.StayBefore, 1, "general");
            await Save(EmailTriggers.StayBefore, 1, "the loft's", property: loft, on: false);
            Stay(new(2026, 12, 20), new(2026, 12, 22), loft, "ben@example.com");
            now = At(19, 10, 1);
            await Sweep();
            Assert.Equal("general", Assert.Single(sent).Subject);
        }

        [Fact]
        public async Task An_email_for_a_property_that_is_not_the_sites_is_refused_and_not_made_general()
        {
            Properties();
            Assert.Equal(SaveEmailStepCommandHandler.NoSuchProperty,
                (await Assert.ThrowsAsync<ConflictException>(() => Save(EmailTriggers.StayBefore, 1, property: Guid.NewGuid()))).Message);
            Assert.Empty(await host.Context.EmailSteps.ToListAsync());

            var other = host.AsTenant(new ElysianTenantInfo { Id = "tenant-2", Identifier = "two", Name = "Two", Platform = PlatformNames.Stays });
            var site = new StudioEmailSite(other.Context, other.TenantAccessor);
            await Assert.ThrowsAsync<ConflictException>(() => new SaveEmailStepCommandHandler(other.Context, Resend(), Clock(), emailSite: site)
                .Handle(new SaveEmailStepCommand(null, EmailTriggers.StayBefore, 1, true, "s", Docs.Words("m"), PropertyId: cabin), default));
        }

        // ---- A shop

        [Fact]
        public async Task After_an_order_waits_for_the_shop_to_complete_it()
        {
            platform = PlatformNames.Shop;
            await Save(EmailTriggers.OrderAfter, 1, "Order #{{order_number}}", "Hi {{customer_name}}, from {{location_name}}");
            var order = Order(ShopMethods.Pickup, At(3, 12));
            now = At(4, 12);
            Assert.Equal("planned 0; nothing due", await Sweep());

            order.Status = ShopOrderStatuses.Completed;
            order.CompletedAt = now;
            await host.Context.SaveChangesAsync();
            await Sweep();
            Assert.Empty(sent);
            now = At(5, 10, 1);
            await Sweep();
            var email = Assert.Single(sent);
            Assert.Equal("Order #1042", email.Subject);
            Assert.Contains("Hi Ana, from Mill Street", email.TextBody);
        }

        [Fact]
        public async Task Around_an_appointment_and_not_when_it_was_booked_after_the_day()
        {
            platform = PlatformNames.Shop;
            await Save(EmailTriggers.AppointmentBefore, 2, "Soon", "{{service_name}} on {{appointment_date}} at {{appointment_time}}, at {{location_name}}");
            await Save(EmailTriggers.AppointmentAfter, 0, "Thanks");
            await Save(EmailTriggers.OrderAfter, 0, "An order");
            Order(ShopMethods.Service, At(10, 14));
            var late = Order(ShopMethods.Service, At(10, 15), "ben@example.com");
            late.PaidAt = At(9, 9);
            late.ServiceAt = ShopServicePlaces.Customer;
            await host.Context.SaveChangesAsync();

            now = At(8, 10, 1);
            await Sweep();
            var before = Assert.Single(sent);
            Assert.Contains("Haircut on Thursday, December 10, 2026 at 2:00 PM, at Mill Street", before.TextBody);

            now = At(10, 14, 10);
            await Sweep();
            Assert.Single(sent);
            now = At(10, 15, 40);
            Assert.Equal("planned 2; sent 2, skipped 0, waiting 0, failed 0", await Sweep());
            Assert.Equal(["Soon", "Thanks", "Thanks"], sent.Select(e => e.Subject));
        }

        [Fact]
        public async Task A_shop_that_gave_up_services_sends_nothing_about_an_appointment()
        {
            platform = PlatformNames.Shop;
            await Save(EmailTriggers.AppointmentBefore, 2);
            Order(ShopMethods.Service, At(10, 14));
            await Sweep();
            active.Remove(ModuleNames.Services);
            now = At(8, 10, 1);
            await Sweep();
            Assert.Empty(sent);
        }

        [Theory]
        [InlineData(PlatformNames.Stays)]
        [InlineData(PlatformNames.Shop)]
        public async Task A_test_of_any_email_fills_in_every_detail(string kind)
        {
            platform = kind;
            Properties();
            foreach (var trigger in StudioEmails.TriggersFor(kind))
            {
                await new SendTestEmailStepCommandHandler(host.Context, Emails(), Resend(), Accessor(), Clock(), emailSite: Site())
                    .Handle(new SendTestEmailStepCommand(trigger.Key, Math.Max(2, StudioEmails.LeastDays(trigger.Key)), "Hello",
                        Docs.Of(Docs.P([.. trigger.Tags.Select(Docs.Tag)]))), default);
            }
            Assert.Equal(StudioEmails.TriggersFor(kind).Count, sent.Count);
            Assert.All(sent, e => Assert.DoesNotContain("{{", e.TextBody + e.HtmlBody));
        }

        // ---- Helpers

        /// <summary>A time in New York in December 2026, or later days counted on from it</summary>
        private static DateTimeOffset At(int day, int hour, int minute = 0) => new DateTimeOffset(2026, 12, day, hour, minute, 0, TimeSpan.FromHours(-5)).ToUniversalTime();

        private void Properties(string zone = NewYork)
        {
            foreach (var (id, name, order) in new[] { (cabin, "The Lake Cabin", 0), (loft, "The Loft", 1) })
            {
                host.Context.StayProperties.Add(new StayProperty
                {
                    StayPropertyId = id, Slug = $"p{order}", Name = name, TimeZone = zone, SortOrder = order, Status = StayPropertyStatuses.Listed,
                    CheckInTime = new TimeOnly(15, 0), CheckOutTime = new TimeOnly(11, 0),
                });
            }
            host.Context.SaveChanges();
        }

        private StayBooking Stay(DateOnly from, DateOnly to, Guid? property = null, string mail = "ana@example.com", DateTimeOffset? booked = null)
        {
            var stay = new StayBooking
            {
                StayBookingId = Guid.NewGuid(), Reference = "S1", StayPropertyId = property ?? cabin, PropertyName = property == loft ? "The Loft" : "The Lake Cabin", PropertySlug = "p",
                CheckIn = from, CheckOut = to, Guests = 2, GuestName = "Ana Reyes", GuestEmail = mail, Status = StayBookingStatuses.Confirmed, Source = StayBookingSources.Site,
                Currency = "usd", ConfirmedAt = booked ?? now,
            };
            host.Context.StayBookings.Add(stay);
            host.Context.SaveChanges();
            return stay;
        }

        private ShopOrder Order(string method, DateTimeOffset start, string mail = "ana@example.com")
        {
            var order = new ShopOrder
            {
                ShopOrderId = Guid.NewGuid(), Number = 1042, BusinessLocationId = Guid.NewGuid(), LocationName = "Mill Street", TimeZone = NewYork, Method = method, Currency = "usd",
                Status = ShopOrderStatuses.New, CustomerName = "Ana Reyes", CustomerEmail = mail, WindowStart = start, WindowEnd = start.AddMinutes(30), PaidAt = now, PaidCents = 4000,
                Lines = [new ShopOrderLine { ShopOrderLineId = Guid.NewGuid(), Name = "Haircut", Quantity = 1 }],
            };
            if (!host.Context.BusinessLocations.Any())
            {
                // The shop's clock, which its sending hours are kept on
                host.Context.BusinessLocations.Add(new BusinessLocation { BusinessLocationId = order.BusinessLocationId, Slug = "mill", Name = "Mill Street", TimeZone = NewYork, Country = "US" });
            }
            host.Context.ShopOrders.Add(order);
            host.Context.SaveChanges();
            return order;
        }

        private TimeProvider Clock()
        {
            var clock = new Mock<TimeProvider>();
            clock.Setup(c => c.GetUtcNow()).Returns(() => now);
            return clock.Object;
        }

        private IEmailService Emails()
        {
            var emails = new Mock<IEmailService>();
            emails.Setup(e => e.SendAsync(It.IsAny<OutgoingEmail>(), It.IsAny<CancellationToken>()))
                .Callback<OutgoingEmail, CancellationToken>((email, _) => sent.Add(email)).ReturnsAsync("email-1");
            return emails.Object;
        }

        private static ITenantSettings<ResendSettings> Resend() => new FixedTenantSettings<ResendSettings>(new ResendSettings { ToEmailAddress = "owner@example.com" });

        private IMultiTenantContextAccessor<ElysianTenantInfo> Accessor() => TestHost.InSandbox(platform);

        private StudioEmailSite Site()
        {
            var modules = new Mock<ITenantModuleService>();
            modules.Setup(m => m.GetActiveModulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(active);
            return new StudioEmailSite(host.Context, Accessor(), modules.Object);
        }

        private Task<EmailStepsModel> Steps() => new GetEmailStepsQueryHandler(host.Context, Resend(), emailSite: Site()).Handle(new GetEmailStepsQuery(), default);

        private Task<EmailStepsModel> Save(string trigger, int days, string subject = "s", string message = "m", Guid? property = null, bool on = true) =>
            new SaveEmailStepCommandHandler(host.Context, Resend(), Clock(), emailSite: Site())
                .Handle(new SaveEmailStepCommand(null, trigger, days, on, subject, Docs.Str(message), PropertyId: property), default);

        private Task<string> Sweep() =>
            new RunStudioSweepCommandHandler(new StudioEmailSweep(host.Context, Emails(), Resend(), Accessor(), Clock(), NullLogger<StudioEmailSweep>.Instance, emailSite: Site()),
                host.Context, Clock()).Handle(new RunStudioSweepCommand(), default);
    }
}
