using System.Globalization;
using Elysian.Application.Features.RichText;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Studio
{
    /// <summary>An email as a site starts with it, always off. The words are plain, with {{tags}}.</summary>
    public sealed record EmailStart(string Trigger, int Days, string Subject, string Message);

    /// <summary>
    /// What differs between the kinds of site: what can start an email, what it can fill in, and the wording
    /// a site begins with. A photographer's are in the other half of this class and are the ones used for a
    /// site of no known kind.
    /// </summary>
    public static partial class StudioEmails
    {
        private static readonly string[] Guest = [GuestName, GuestFullName, SiteName];
        private static readonly string[] Customer = [CustomerName, CustomerFullName, SiteName];
        private static readonly string[] Stay = [.. Guest, PropertyName, CheckIn, CheckOut, Nights];
        private static readonly string[] Appointment = [.. Customer, ServiceName, AppointmentDate, AppointmentTime, LocationName];

        private static readonly IReadOnlyList<EmailTriggerInfo> StayTriggers =
        [
            new(EmailTriggers.InquiryReceived, "When someone writes through your contact form", false, "", Guest),
            new(EmailTriggers.StayBefore, "Before check-in", true, "days before check-in", Stay),
            new(EmailTriggers.StayCheckout, "Before checkout", true, "days before checkout", Stay),
            new(EmailTriggers.StayAfter, "After checkout", true, "days after checkout", Stay),
            new(EmailTriggers.ContractUnsigned, "An agreement is still unsigned", true, "days after it was sent", [.. Stay, DocumentName]),
        ];

        private static readonly IReadOnlyList<EmailTriggerInfo> ShopTriggers =
        [
            new(EmailTriggers.InquiryReceived, "When someone writes through your contact form", false, "", Customer),
            new(EmailTriggers.OrderAfter, "After an order is completed", true, "days after it is completed", [.. Customer, OrderNumber, LocationName]),
            new(EmailTriggers.AppointmentBefore, "Before an appointment", true, "days before it starts", Appointment),
            new(EmailTriggers.AppointmentAfter, "After an appointment", true, "days after it ends", Appointment),
            new(EmailTriggers.PaymentDue, "A payment is coming due", true, "days before it is due", [.. Customer, DocumentName, Amount, DueDate]),
            new(EmailTriggers.PaymentLate, "A payment is late", true, "days after it was due", [.. Customer, DocumentName, Amount, DueDate]),
        ];

        // Lines only the owner can write. An email that still holds one can be kept and can't be turned on.
        private const string ArrivalPrompt = "[Add how to find it, where to park and how to get in.]";
        private const string CheckoutPrompt = "[Add anything guests should do before they leave.]";
        private static readonly string[] Prompts = [ArrivalPrompt, CheckoutPrompt];

        private static readonly IReadOnlyList<EmailStart> StayDefaults =
        [
            new(EmailTriggers.InquiryReceived, 0, "Thanks for getting in touch",
                "Hi {{guest_name}},\n\nThank you for your message. We have it and will write back soon, usually within a day or two.\n\n{{site_name}}"),
            new(EmailTriggers.StayBefore, 3, "Your stay at {{property_name}} is coming up",
                "Hi {{guest_name}},\n\nWe’re looking forward to having you at {{property_name}}. You can check in on {{check_in}}.\n\n" + ArrivalPrompt
                + "\n\nIf you have any questions, reply to this email.\n\n{{site_name}}"),
            new(EmailTriggers.StayCheckout, 1, "Your checkout from {{property_name}}",
                "Hi {{guest_name}},\n\nWe hope you’ve enjoyed {{property_name}}. Checkout is on {{check_out}}.\n\n" + CheckoutPrompt + "\n\n{{site_name}}"),
            new(EmailTriggers.StayAfter, 1, "Thank you for staying at {{property_name}}",
                "Hi {{guest_name}},\n\nThank you for staying at {{property_name}}. We hope you had a good trip home. If you left anything behind, or something wasn’t right, reply to this email and tell us.\n\n{{site_name}}"),
            new(EmailTriggers.ContractUnsigned, 3, "Your agreement for {{property_name}}",
                "Hi {{guest_name}},\n\nThe agreement for your stay at {{property_name}} is still waiting for your signature. It takes a couple of minutes: the button below opens it.\n\nIf anything in it isn’t clear, reply to this email.\n\n{{site_name}}"),
        ];

        private static readonly IReadOnlyList<EmailStart> ShopDefaults =
        [
            new(EmailTriggers.InquiryReceived, 0, "Thanks for getting in touch",
                "Hi {{customer_name}},\n\nThank you for your message. We have it and will write back soon, usually within a day or two.\n\n{{site_name}}"),
            new(EmailTriggers.OrderAfter, 1, "Thank you for your order",
                "Hi {{customer_name}},\n\nThank you for order #{{order_number}}. We hope you enjoyed it. If anything wasn’t right, reply to this email and we’ll sort it out.\n\n{{site_name}}"),
            new(EmailTriggers.AppointmentBefore, 2, "Your appointment on {{appointment_date}}",
                "Hi {{customer_name}},\n\nA note that your {{service_name}} is on {{appointment_date}} at {{appointment_time}}, at {{location_name}}. If you can’t make it, reply to this email as soon as you can.\n\n{{site_name}}"),
            new(EmailTriggers.AppointmentAfter, 1, "Thank you",
                "Hi {{customer_name}},\n\nThank you for coming in for your {{service_name}}. If you have any questions, reply to this email.\n\n{{site_name}}"),
            new(EmailTriggers.PaymentDue, 3, "A payment of {{amount}} is due on {{due_date}}",
                "Hi {{customer_name}},\n\nA payment of {{amount}} for {{document_name}} is due on {{due_date}}. The button below opens the invoice.\n\nIf you have any questions, reply to this email.\n\n{{site_name}}"),
            new(EmailTriggers.PaymentLate, 3, "A payment of {{amount}} was due on {{due_date}}",
                "Hi {{customer_name}},\n\nA payment of {{amount}} for {{document_name}} was due on {{due_date}} and hasn’t arrived yet. The button below opens the invoice. If it is already on its way, thank you.\n\n{{site_name}}"),
        ];

        /// <summary>Everything that can start an email on a kind of site, whichever modules it has</summary>
        public static IReadOnlyList<EmailTriggerInfo> TriggersFor(string? platform) => PlatformCatalog.Of(platform).Key switch
        {
            PlatformNames.Stays => StayTriggers,
            PlatformNames.Shop => ShopTriggers,
            _ => Triggers,
        };

        public static IReadOnlyList<EmailStart> DefaultsFor(string? platform) => PlatformCatalog.Of(platform).Key switch
        {
            PlatformNames.Stays => StayDefaults,
            PlatformNames.Shop => ShopDefaults,
            _ => Defaults,
        };

        /// <summary>What this kind of site calls the person written to: the tags a photographer's wording uses, and its own in their place</summary>
        public static IReadOnlyList<(string From, string To)> NameTagsFor(string? platform) => PlatformCatalog.Of(platform).Key switch
        {
            PlatformNames.Stays => [(ClientName, GuestName), (ClientFullName, GuestFullName)],
            PlatformNames.Shop => [(ClientName, CustomerName), (ClientFullName, CustomerFullName)],
            _ => [],
        };

        /// <summary>
        /// The tags kept wording is read with: the trigger's on any kind of site, and every name for the
        /// person. Reading is generous where saving is strict, so nothing already written is ever sent
        /// with a tag showing.
        /// </summary>
        private static string[] ReadableTags(string trigger) =>
        [
            .. new[] { Triggers, StayTriggers, ShopTriggers }.SelectMany(list => list.Where(t => t.Key == trigger)).SelectMany(t => t.Tags)
                .Concat([ClientName, ClientFullName, GuestName, GuestFullName, CustomerName, CustomerFullName, SiteName]).Distinct(),
        ];

        /// <summary>The first line still waiting for its owner's own words, or null</summary>
        public static string? PromptIn(RichDoc? message)
        {
            var words = RichText.RichText.PlainText(message);
            return Prompts.FirstOrDefault(prompt => words.Contains(prompt, StringComparison.OrdinalIgnoreCase)
                || words.Contains(prompt.Trim('[', ']'), StringComparison.OrdinalIgnoreCase));
        }

        private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("en-US");

        private static string LongDay(DateOnly day) => day.ToString("dddd, MMMM d, yyyy", Culture);

        public static Dictionary<string, string> WithStay(this Dictionary<string, string> values, string propertyName, DateOnly checkIn, DateOnly checkOut,
            TimeOnly? checkInTime, TimeOnly? checkOutTime)
        {
            var nights = checkOut.DayNumber - checkIn.DayNumber;
            values[PropertyName] = propertyName;
            values[CheckIn] = LongDay(checkIn) + (checkInTime is { } from ? $" from {from.ToString("h:mm tt", Culture)}" : "");
            values[CheckOut] = LongDay(checkOut) + (checkOutTime is { } by ? $" by {by.ToString("h:mm tt", Culture)}" : "");
            values[Nights] = nights == 1 ? "1 night" : $"{nights} nights";
            return values;
        }

        public static Dictionary<string, string> WithAppointment(this Dictionary<string, string> values, string service, string location, DateTimeOffset start, TimeZoneInfo zone)
        {
            var local = TimeZoneInfo.ConvertTime(start, zone);
            values[ServiceName] = service;
            values[LocationName] = location;
            values[AppointmentDate] = local.ToString("dddd, MMMM d, yyyy", Culture);
            values[AppointmentTime] = local.ToString("h:mm tt", Culture);
            return values;
        }
    }

    /// <summary>
    /// What a site's automatic emails need to know of the site: its kind, what it is offered to start one
    /// with, and the clock its sending hours are kept on.
    /// </summary>
    public class StudioEmailSite(ElysianContext context, IMultiTenantContextAccessor<ElysianTenantInfo>? multiTenantContextAccessor = null, ITenantModuleService? modules = null,
        ITenantSettings<BookingSettings>? bookingSettings = null)
    {
        /// <summary>The site's platform: stays, shop, or a photographer's for every other</summary>
        public string Platform => PlatformCatalog.Of(multiTenantContextAccessor?.MultiTenantContext?.TenantInfo?.Platform).Key;

        public bool IsPhotographer => Platform is not (PlatformNames.Stays or PlatformNames.Shop);

        /// <summary>
        /// What can start an email here. A shop is offered the ones for what it sells: orders with ordering,
        /// appointments with services. One that is only a website has its contact form alone.
        /// </summary>
        public async Task<IReadOnlyList<EmailTriggerInfo>> TriggersAsync(CancellationToken cancellationToken)
        {
            var all = StudioEmails.TriggersFor(Platform);
            if (Platform != PlatformNames.Shop || modules == null)
            {
                return all;
            }
            var active = await modules.GetActiveModulesAsync(cancellationToken);
            return
            [
                .. all.Where(t => t.Key switch
                {
                    EmailTriggers.OrderAfter => active.Contains(ModuleNames.Shop),
                    EmailTriggers.AppointmentBefore or EmailTriggers.AppointmentAfter => active.Contains(ModuleNames.Services),
                    _ => true,
                }),
            ];
        }

        /// <summary>
        /// The zone the sending hours are kept in. A stay's or a shop's site has no session settings to say
        /// one: it keeps the clock of its first property or location that is on the site.
        /// </summary>
        public async Task<TimeZoneInfo> ZoneAsync(CancellationToken cancellationToken)
        {
            var id = Platform switch
            {
                PlatformNames.Stays => await context.StayProperties.AsNoTracking()
                    .OrderBy(p => p.Status == StayPropertyStatuses.Listed ? 0 : 1).ThenBy(p => p.SortOrder).ThenBy(p => p.CreatedAt).Select(p => p.TimeZone).FirstOrDefaultAsync(cancellationToken),
                PlatformNames.Shop => await context.BusinessLocations.AsNoTracking()
                    .OrderBy(l => l.IsHidden).ThenBy(l => l.SortOrder).ThenBy(l => l.CreatedAt).Select(l => l.TimeZone).FirstOrDefaultAsync(cancellationToken),
                _ => null,
            };
            return StudioEmailTimes.Find(id) ?? StudioEmails.Zone(bookingSettings?.Value);
        }
    }

    /// <summary>When an email counted in days goes: ten in the morning, on the clock of the place it is about</summary>
    public static class StudioEmailTimes
    {
        private static readonly TimeOnly Morning = new(10, 0);

        public static TimeZoneInfo? Find(string? id) => !string.IsNullOrWhiteSpace(id) && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) ? zone : null;

        /// <summary>A day and a time on a place's own clock, as a moment. An hour the clocks skip is read as the one after it.</summary>
        public static DateTimeOffset Moment(DateOnly day, TimeOnly time, TimeZoneInfo zone)
        {
            var local = day.ToDateTime(time);
            if (zone.IsInvalidTime(local))
            {
                local = local.AddHours(1);
            }
            return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
        }

        public static DateTimeOffset MorningOf(DateOnly day, TimeZoneInfo zone) => Moment(day, Morning, zone);

        public static DateOnly DayOf(DateTimeOffset at, TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).Date);

        public static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;
    }
}
