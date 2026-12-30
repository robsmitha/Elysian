using System.Globalization;
using System.Net;
using System.Text.Json;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.RichText;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Studio
{
    /// <param name="UsesDays">False for a trigger that sends at once</param>
    /// <param name="Tags">The {{tags}} its wording may use</param>
    public sealed record EmailTriggerInfo(string Key, string Label, bool UsesDays, string DaysLabel, IReadOnlyList<string> Tags);

    public sealed record EmailButton(string Label, string Url);

    /// <summary>
    /// The wording and the look of a site's automatic email, and the rules about when one may go. One plain
    /// layout for every kind. Nothing typed by anyone is ever markup: wording is filled as plain text and
    /// HTML-encoded whole. No I/O.
    /// </summary>
    public static partial class StudioEmails
    {
        public const string ClientName = "client_name";
        public const string ClientFullName = "client_full_name";
        public const string SiteName = "site_name";
        public const string SessionName = "session_name";
        public const string SessionDate = "session_date";
        public const string SessionTime = "session_time";
        public const string DocumentName = "document_name";
        public const string Amount = "amount";
        public const string DueDate = "due_date";
        public const string GalleryName = "gallery_name";
        public const string ChooseBy = "choose_by";

        // What a stay's or a shop's emails call the same person, and what those emails can fill in
        public const string GuestName = "guest_name";
        public const string GuestFullName = "guest_full_name";
        public const string CustomerName = "customer_name";
        public const string CustomerFullName = "customer_full_name";
        public const string PropertyName = "property_name";
        public const string CheckIn = "check_in";
        public const string CheckOut = "check_out";
        public const string Nights = "nights";
        public const string OrderNumber = "order_number";
        public const string LocationName = "location_name";
        public const string ServiceName = "service_name";
        public const string AppointmentDate = "appointment_date";
        public const string AppointmentTime = "appointment_time";

        /// <summary>Automatic email goes out between these hours in the site's own time zone</summary>
        public const int FirstHour = 9;
        public const int LastHour = 20;

        private static readonly string[] Who = [ClientName, ClientFullName, SiteName];
        private static readonly string[] Session = [.. Who, SessionName, SessionDate, SessionTime];

        /// <summary>What can start an email on a photographer's site. Another kind of site has its own list (<see cref="TriggersFor"/>).</summary>
        public static readonly IReadOnlyList<EmailTriggerInfo> Triggers =
        [
            new(EmailTriggers.InquiryReceived, "When someone writes through your contact form", false, "", Who),
            new(EmailTriggers.SessionBefore, "Before a session", true, "days before it starts", Session),
            new(EmailTriggers.SessionAfter, "After a session", true, "days after it ends", Session),
            new(EmailTriggers.ContractUnsigned, "A contract is still unsigned", true, "days after it was sent", [.. Who, DocumentName]),
            new(EmailTriggers.PaymentDue, "A payment is coming due", true, "days before it is due", [.. Who, DocumentName, Amount, DueDate]),
            new(EmailTriggers.PaymentLate, "A payment is late", true, "days after it was due", [.. Who, DocumentName, Amount, DueDate]),
            new(EmailTriggers.ChoicesDue, "A client hasn’t chosen their photos", true, "days before they must choose", [.. Who, GalleryName, ChooseBy]),
        ];

        /// <summary>A trigger as one kind of site has it, or null when that kind doesn't</summary>
        /// <param name="platform">The site's platform; a photographer's when left out</param>
        public static EmailTriggerInfo? Trigger(string? key, string? platform = null) => TriggersFor(platform).FirstOrDefault(t => t.Key == key);

        /// <summary>The steps a site starts with: sensible wording, every one off</summary>
        public static readonly IReadOnlyList<EmailStart> Defaults =
        [
            new(EmailTriggers.InquiryReceived, 0, "Thanks for getting in touch",
                "Hi {{client_name}},\n\nThank you for your message. I have it and will write back soon, usually within a day or two.\n\n{{site_name}}"),
            new(EmailTriggers.SessionBefore, 7, "Your {{session_name}} is a week away",
                "Hi {{client_name}},\n\nJust a note that your {{session_name}} is on {{session_date}} at {{session_time}}. If anything has changed, reply to this email and let me know.\n\n{{site_name}}"),
            new(EmailTriggers.SessionBefore, 1, "See you tomorrow",
                "Hi {{client_name}},\n\nLooking forward to your {{session_name}} tomorrow, {{session_date}} at {{session_time}}.\n\n{{site_name}}"),
            new(EmailTriggers.SessionAfter, 2, "Thank you",
                "Hi {{client_name}},\n\nThank you for your {{session_name}}. It was a pleasure. I will be in touch when your photos are ready.\n\n{{site_name}}"),
            new(EmailTriggers.ContractUnsigned, 3, "A reminder to sign: {{document_name}}",
                "Hi {{client_name}},\n\nYour contract, {{document_name}}, is waiting for your signature. The button below opens it.\n\n{{site_name}}"),
            new(EmailTriggers.PaymentDue, 3, "A payment of {{amount}} is due on {{due_date}}",
                "Hi {{client_name}},\n\nA payment of {{amount}} for {{document_name}} is due on {{due_date}}. The button below opens it.\n\n{{site_name}}"),
            new(EmailTriggers.PaymentLate, 3, "A payment of {{amount}} was due on {{due_date}}",
                "Hi {{client_name}},\n\nA payment of {{amount}} for {{document_name}} was due on {{due_date}} and hasn't arrived yet. The button below opens it. If it is already on its way, thank you.\n\n{{site_name}}"),
            new(EmailTriggers.ChoicesDue, 3, "A reminder to choose your photos by {{choose_by}}",
                "Hi {{client_name}},\n\nYour gallery, {{gallery_name}}, is waiting for your choices. Please mark your favorites and send me your list by {{choose_by}}. The button below opens it.\n\n{{site_name}}"),
        ];

        /// <summary>What is wrong with a step, by field, in plain words. Empty when it can be saved.</summary>
        /// <param name="platform">The site's platform: what may start its emails, and what they can fill in</param>
        /// <param name="enabled">It is to be sent: a starting email's line left for its owner to write must have been written</param>
        public static Dictionary<string, string> Problems(string? trigger, int days, string? subject, JsonElement? message, string? platform = null, bool enabled = false)
        {
            var problems = new Dictionary<string, string>();
            var info = Trigger(trigger, platform);
            if (info == null)
            {
                problems["trigger"] = "Choose what starts this email.";
                return problems;
            }
            var least = LeastDays(info.Key);
            if (info.UsesDays && (days < least || days > EmailStep.MaxDays))
            {
                problems["days"] = $"Choose from {least} to {EmailStep.MaxDays} days.";
            }
            Check("subject", subject, EmailStep.MaxSubjectLength, "Write a subject.", oneLine: true);
            var words = RichText.RichText.ParseTagged(message, RichTextPreset.Email, MessageOptions(info));
            if (!words.Ok)
            {
                problems["message"] = words.Problems[0];
            }
            else if (words.Doc == null)
            {
                problems["message"] = "Write a message.";
            }
            else if (enabled && PromptIn(words.Doc) is { } prompt)
            {
                problems["message"] = $"Before you turn this on, replace the line “{prompt}” with your own words, or delete it.";
            }
            return problems;

            void Check(string field, string? wording, int max, string empty, bool oneLine)
            {
                var text = wording?.Trim() ?? string.Empty;
                if (text.Length == 0)
                {
                    problems[field] = empty;
                }
                else if (text.Length > max)
                {
                    problems[field] = $"Keep it to {max:N0} characters.";
                }
                else if (text.Any(c => char.IsControl(c) && !(c is '\n' or '\r' or '\t' && !oneLine)))
                {
                    problems[field] = oneLine ? "A subject must be a single line." : "The message has characters that can't be sent.";
                }
                else if (ClientGalleryEmails.TagsIn(text).FirstOrDefault(tag => !info.Tags.Contains(tag)) is { } unknown)
                {
                    problems[field] = $"{{{{{unknown}}}}} isn't something this email can fill in. It can use: {string.Join(", ", info.Tags.Select(t => $"{{{{{t}}}}}"))}.";
                }
            }
        }

        /// <summary>The fewest days a trigger takes. Must match the admin app's leastDays.</summary>
        public static int LeastDays(string trigger) => trigger switch
        {
            // The day before is the fixed reminder's
            EmailTriggers.AppointmentBefore => 2,
            EmailTriggers.SessionBefore or EmailTriggers.PaymentDue or EmailTriggers.ChoicesDue or EmailTriggers.StayBefore or EmailTriggers.StayCheckout => 1,
            _ => 0,
        };

        /// <summary>What a trigger's message may hold: an email's formatting and that trigger's tags</summary>
        public static RichTextOptions MessageOptions(EmailTriggerInfo info) => new(info.Tags, EmailStep.MaxMessageLength);

        /// <summary>A step's message as a document. One written before there was an editor is read as its paragraphs, its tags as tags.</summary>
        public static RichDoc? MessageOf(EmailStep step) => RichText.RichText.Read(step.Message, RichTextPreset.Email, ReadableTags(step.Trigger));

        /// <summary>A starting step's message, which is written here as plain words, as the document that is kept</summary>
        public static string DefaultMessage(string trigger, string words, string? platform = null) => RichText.RichText.FromText(words, Trigger(trigger, platform)!.Tags)!.Json;

        public static string FirstName(string name) => name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? name;

        public static Dictionary<string, string> Values(string siteName, string clientName) => new()
        {
            [ClientName] = FirstName(clientName),
            [ClientFullName] = clientName,
            [SiteName] = siteName,
            // The same person, as a stay's and a shop's emails name them
            [GuestName] = FirstName(clientName),
            [GuestFullName] = clientName,
            [CustomerName] = FirstName(clientName),
            [CustomerFullName] = clientName,
        };

        public static Dictionary<string, string> WithSession(this Dictionary<string, string> values, string sessionName, DateTimeOffset start, TimeZoneInfo zone)
        {
            var local = TimeZoneInfo.ConvertTime(start, zone);
            values[SessionName] = sessionName;
            values[SessionDate] = local.ToString("dddd, MMMM d, yyyy", CultureInfo.GetCultureInfo("en-US"));
            values[SessionTime] = local.ToString("h:mm tt", CultureInfo.GetCultureInfo("en-US"));
            return values;
        }

        public static string Money(long cents) => (cents / 100m).ToString("C2", CultureInfo.GetCultureInfo("en-US"));

        public static string Day(DateOnly day) => day.ToString("MMMM d, yyyy", CultureInfo.GetCultureInfo("en-US"));

        /// <summary>Values that stand in for real ones in a test sent to the owner</summary>
        public static Dictionary<string, string> SampleValues(string siteName, TimeZoneInfo zone, DateTimeOffset now)
        {
            var values = Values(siteName, "Alex Morgan").WithSession("Classic Portrait", now.AddDays(7), zone);
            values[DocumentName] = "Portrait session agreement";
            values[Amount] = Money(25000);
            values[DueDate] = Day(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now.AddDays(3), zone).Date));
            values[GalleryName] = "The Morgan family";
            values[ChooseBy] = values[DueDate];
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).Date);
            values.WithStay("The Lake Cabin", today.AddDays(3), today.AddDays(7), new TimeOnly(15, 0), new TimeOnly(11, 0));
            values[OrderNumber] = "1042";
            values.WithAppointment("Haircut", "Main Street", now.AddDays(3), zone);
            return values;
        }

        /// <summary>
        /// An email from filled wording. The message is encoded whole and its line breaks kept; the button's
        /// address is the only link, and it is ours.
        /// </summary>
        public static OutgoingEmail Build(string to, string subject, string message, EmailButton? button, string? replyTo, string? footnote = null) =>
            Compose(to, subject, $"""<div style="{Font} white-space: pre-wrap;">{WebUtility.HtmlEncode(message)}</div>""", message, button, replyTo, footnote);

        private const string Font = "font-family: Arial, sans-serif; font-size: 15px; line-height: 1.5; color: #222222;";

        /// <summary>The words, already as HTML and as text, with the button and the footnote every automatic email may have</summary>
        private static OutgoingEmail Compose(string to, string subject, string wordsHtml, string wordsText, EmailButton? button, string? replyTo, string? footnote)
        {
            static string Encode(string value) => WebUtility.HtmlEncode(value);
            const string font = Font;

            var html = wordsHtml
                + (button == null ? string.Empty
                    : $"""<p style="{font}"><a href="{Encode(button.Url)}" style="display: inline-block; padding: 10px 18px; background: #222222; color: #ffffff; text-decoration: none; border-radius: 4px;">{Encode(button.Label)}</a></p>""")
                + (footnote == null ? string.Empty : $"""<p style="font-family: Arial, sans-serif; font-size: 13px; color: #555555;">{Encode(footnote)}</p>""");
            var text = wordsText + (button == null ? string.Empty : $"\n\n{button.Label}: {button.Url}") + (footnote == null ? string.Empty : $"\n\n{footnote}");
            return new OutgoingEmail(to, subject, html, text, ReplyTo: replyTo);
        }

        /// <summary>
        /// An email from a step's wording, filled for one person. Each word and each value is encoded as it is
        /// written, so neither can be read as markup; a line whose details are all empty for this person is
        /// left out. The test an owner sends themselves is built here too, so it is what a client gets.
        /// </summary>
        public static OutgoingEmail Build(string to, string subject, RichDoc? message, IReadOnlyDictionary<string, string> values, EmailButton? button, string? replyTo,
            string? footnote = null) =>
            Compose(to, subject, RichTextEmail.Html(message, values, new RichTextEmailStyle(Text: Font, Link: "color: #222222; text-decoration: underline;")),
                RichText.RichText.PlainText(message, values, dropEmptyTagLines: true), button, replyTo, footnote);

        /// <summary>Whether automatic email may go out now: 9 am to 8 pm where the site is</summary>
        public static bool InSendingHours(DateTimeOffset now, TimeZoneInfo zone)
        {
            var hour = TimeZoneInfo.ConvertTime(now, zone).Hour;
            return hour >= FirstHour && hour < LastHour;
        }

        public static TimeZoneInfo Zone(BookingSettings? settings)
        {
            try
            {
                return settings == null ? TimeZoneInfo.Utc : BookingRules.FromSettings(settings).TimeZone;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return TimeZoneInfo.Utc;
            }
        }
    }

    /// <summary>
    /// The quarter-hourly work for a site's automatic email: writes a row for each email whose reason has
    /// appeared, then sends the ones whose time has come. Both halves can run twice without harm: a row is
    /// unique for its step and its reason, and a row is claimed before it is sent.
    /// </summary>
    public class StudioEmailSweep(ElysianContext context, IEmailService emailService, ITenantSettings<ResendSettings> resendSettings,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider, ILogger<StudioEmailSweep> logger,
        ITenantSettings<BookingSettings>? bookingSettings = null, StudioEmailSite? emailSite = null, ITenantSettings<StaySettings>? staySettings = null)
    {
        private readonly StudioEmailSite site = emailSite ?? new StudioEmailSite(context, bookingSettings: bookingSettings);

        /// <summary>The most sent in one run; the rest wait for the next, a quarter of an hour on</summary>
        public const int BatchSize = 25;

        /// <summary>Days running an email may find the day's share used up before it is given up</summary>
        public const int MaxDaysRefused = 3;

        public const string StepOff = "This email was turned off before it was due.";
        public const string ReasonGone = "What it was about had changed by the time it was due.";
        public const string AlreadyAnswered = "You had already replied.";
        public const string TooLate = "Its time had passed before it could be sent.";
        public const string GaveUp = "Today's email limit was reached three days running, so this was not sent.";
        public const string NotFinished = "Sending did not finish. It may or may not have gone.";
        public const string CouldNotSend = "The email could not be sent.";

        private string SiteName
        {
            get
            {
                var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!;
                return string.IsNullOrWhiteSpace(tenant.Name) ? tenant.Identifier! : tenant.Name.Trim();
            }
        }

        /// <summary>Writes the rows that are missing. Returns how many were written.</summary>
        public async Task<int> PlanAsync(CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            var steps = await context.EmailSteps.AsNoTracking().Where(s => s.Enabled && s.EnabledAt != null).ToListAsync(cancellationToken);
            // Only what this kind of site is offered: a shop that gave up services sends nothing about appointments
            var offered = (await site.TriggersAsync(cancellationToken)).Select(t => t.Key).ToHashSet();
            steps = [.. steps.Where(s => offered.Contains(s.Trigger))];
            if (steps.Count == 0)
            {
                return 0;
            }

            var wanted = new List<StudioEmail>();
            StudioEmail Row(EmailStep step, string about, DateTimeOffset due, string email, string name) => new()
            {
                StudioEmailId = Guid.NewGuid(),
                StepId = step.StepId,
                Trigger = step.Trigger,
                DedupeKey = $"{step.StepId:N}:{about}",
                ToEmail = email,
                ToName = name.Length > 100 ? name[..100] : name,
                DueAt = due,
                Status = StudioEmailStatuses.Pending,
            };

            if (steps.Any(s => s.Trigger == EmailTriggers.InquiryReceived))
            {
                var since = now.AddDays(-2);
                var inquiries = await context.StudioInquiries.AsNoTracking().Where(i => !i.IsSpam && i.ReceivedAt >= since).ToListAsync(cancellationToken);
                foreach (var step in steps.Where(s => s.Trigger == EmailTriggers.InquiryReceived))
                {
                    wanted.AddRange(inquiries.Where(i => i.ReceivedAt >= step.EnabledAt).Select(i =>
                    {
                        var row = Row(step, $"i:{i.InquiryId:N}", i.ReceivedAt, i.Email, i.Name);
                        row.InquiryId = i.InquiryId;
                        row.ContactId = i.ContactId;
                        return row;
                    }));
                }
            }

            if (steps.Any(s => s.Trigger is EmailTriggers.SessionBefore or EmailTriggers.SessionAfter))
            {
                var longest = steps.Where(s => s.Trigger == EmailTriggers.SessionAfter).Select(s => s.Days).DefaultIfEmpty(0).Max();
                var from = now.AddDays(-longest - 2);
                var bookings = await context.SessionBookings.AsNoTracking()
                    .Where(b => b.Status == SessionBookingStatuses.Confirmed && !b.IsPreview && !b.IsTest && b.End >= from)
                    .ToListAsync(cancellationToken);
                foreach (var step in steps.Where(s => s.Trigger == EmailTriggers.SessionBefore))
                {
                    wanted.AddRange(from b in bookings
                                    let due = b.Start.AddDays(-step.Days)
                                    // Not for a session booked after its reminder's day had gone, nor one whose day went before the step was on
                                    where b.Start > now && due >= step.EnabledAt && due >= b.CreatedAt && (step.SessionProductId == null || step.SessionProductId == b.ProductId)
                                    select WithBooking(Row(step, $"b:{b.SessionBookingId:N}", due, b.ClientEmail, b.ClientName), b));
                }
                foreach (var step in steps.Where(s => s.Trigger == EmailTriggers.SessionAfter))
                {
                    wanted.AddRange(from b in bookings
                                    where b.End <= now && b.End >= step.EnabledAt && b.End.AddDays(step.Days) >= now.AddDays(-2)
                                        && (step.SessionProductId == null || step.SessionProductId == b.ProductId)
                                    select WithBooking(Row(step, $"b:{b.SessionBookingId:N}", b.End.AddDays(step.Days), b.ClientEmail, b.ClientName), b));
                }
            }

            wanted.AddRange(await StudioEmailReasons.DocumentRowsAsync(context, steps, now, Row, cancellationToken));
            wanted.AddRange(await StudioEmailReasons.ChoiceRowsAsync(context, steps, now, Row, cancellationToken));
            wanted.AddRange(await StudioEmailReasons.StayRowsAsync(context, steps, now, Row, cancellationToken));
            wanted.AddRange(await StudioEmailReasons.OrderRowsAsync(context, steps, now, Row, cancellationToken));

            if (wanted.Count == 0)
            {
                return 0;
            }
            var keys = wanted.Select(w => w.DedupeKey).ToList();
            var known = (await context.StudioEmails.AsNoTracking().Where(e => keys.Contains(e.DedupeKey)).Select(e => e.DedupeKey).ToListAsync(cancellationToken)).ToHashSet();
            var fresh = wanted.Where(w => known.Add(w.DedupeKey)).ToList();
            if (fresh.Count == 0)
            {
                return 0;
            }
            context.StudioEmails.AddRange(fresh);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Another run wrote one of these first. Nothing is lost: the next run writes the rest.
                foreach (var row in fresh)
                {
                    context.Entry(row).State = EntityState.Detached;
                }
                return 0;
            }
            return fresh.Count;

            static StudioEmail WithBooking(StudioEmail row, SessionBooking booking)
            {
                row.BookingId = booking.SessionBookingId;
                return row;
            }
        }

        /// <summary>Sends what is due. Returns a line for the job's log: counts only.</summary>
        public async Task<string> SendDueAsync(CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            var zone = await site.ZoneAsync(cancellationToken);
            var inHours = StudioEmails.InSendingHours(now, zone);
            var due = await context.StudioEmails
                .Where(e => e.Status == StudioEmailStatuses.Pending && e.DueAt <= now && (inHours || e.Trigger == EmailTriggers.InquiryReceived))
                .OrderBy(e => e.DueAt)
                .Take(BatchSize)
                .ToListAsync(cancellationToken);
            if (due.Count == 0)
            {
                return "nothing due";
            }

            var stepIds = due.Select(e => e.StepId).Distinct().ToList();
            var steps = await context.EmailSteps.AsNoTracking().Where(s => stepIds.Contains(s.StepId)).ToDictionaryAsync(s => s.StepId, cancellationToken);
            var replyTo = await context.OwnerAddressAsync(resendSettings.Value, cancellationToken);
            var today = DateOnly.FromDateTime(now.UtcDateTime);
            var offered = (await site.TriggersAsync(cancellationToken)).Select(t => t.Key).ToHashSet();
            var holdArrival = site.Platform == PlatformNames.Stays && staySettings?.Value.HoldArrivalUntilSigned == true;
            var (sent, skipped, waiting, failed) = (0, 0, 0, 0);

            foreach (var row in due)
            {
                if (!steps.TryGetValue(row.StepId, out var step) || !step.Enabled || !offered.Contains(row.Trigger))
                {
                    await CloseAsync(row, StudioEmailStatuses.Skipped, StepOff, cancellationToken);
                    skipped++;
                    continue;
                }

                var reason = await StudioEmailReasons.CheckAsync(context, row, step, now, SiteName, zone, cancellationToken, holdArrival);
                if (reason.MovedTo is { } later)
                {
                    row.DueAt = later;
                    row.Note = reason.HeldStay is { } held && await TellHeldAsync(held, replyTo, cancellationToken) ? StudioEmailReasons.HeldAndTold : reason.Note;
                    await context.SaveChangesAsync(cancellationToken);
                    waiting++;
                    continue;
                }
                if (reason.Skip != null)
                {
                    await CloseAsync(row, StudioEmailStatuses.Skipped, reason.Skip, cancellationToken);
                    skipped++;
                    continue;
                }

                if (!await ClaimAsync(row, cancellationToken))
                {
                    continue;
                }
                var subject = ClientGalleryEmails.FillSubject(step.Subject, reason.Values!);
                try
                {
                    var button = reason.Button == null ? null : await reason.Button(cancellationToken);
                    await emailService.SendAsync(StudioEmails.Build(row.ToEmail, subject, StudioEmails.MessageOf(step), reason.Values!, button, replyTo), cancellationToken);
                    row.Subject = subject.Length > 200 ? subject[..200] : subject;
                    row.SentAt = timeProvider.GetUtcNow();
                    await CloseAsync(row, StudioEmailStatuses.Sent, null, cancellationToken);
                    sent++;
                }
                catch (Exception ex) when (ClientGalleryMailer.IsRefusal(ex))
                {
                    // The day's share is used up: this one and the rest wait for tomorrow, and nothing is dropped
                    if (row.RefusedOn != today)
                    {
                        row.RefusedOn = today;
                        row.DaysRefused++;
                    }
                    var gaveUp = row.DaysRefused >= MaxDaysRefused;
                    await CloseAsync(row, gaveUp ? StudioEmailStatuses.Failed : StudioEmailStatuses.Pending, gaveUp ? GaveUp : null, cancellationToken);
                    waiting += gaveUp ? 0 : 1;
                    failed += gaveUp ? 1 : 0;
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The kind, never the address or what the email said
                    logger.LogError(ex, "An automatic email ({Trigger}) could not be sent", row.Trigger);
                    await CloseAsync(row, StudioEmailStatuses.Failed, CouldNotSend, cancellationToken);
                    failed++;
                }
            }
            return $"sent {sent}, skipped {skipped}, waiting {waiting}, failed {failed}";
        }

        /// <summary>Tells the owner a guest's arrival email is waiting for a signature with their stay nearly here. False when it couldn't be, so it is tried again.</summary>
        private async Task<bool> TellHeldAsync(StayBooking stay, string? owner, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(owner))
            {
                return false;
            }
            try
            {
                await emailService.SendAsync(StudioEmails.Build(owner, $"{stay.GuestName} hasn't signed their agreement",
                    $"{stay.GuestName} arrives at {stay.PropertyName} on {StudioEmails.Day(stay.CheckIn)} and hasn't signed their agreement, so the email you send before check-in is being held.\n\nIt goes by itself soon after they sign. If you would rather they had it now, turn off “Hold the arrival email until it's signed” under Guests, Agreements, or withdraw the agreement. You can also send them the agreement again from Reservations.",
                    null, stay.GuestEmail), cancellationToken);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "The owner couldn't be told that an arrival email is held");
                return false;
            }
        }

        /// <summary>Takes a row for sending. It reads as failed until the send finishes, so a crash can't send it twice.</summary>
        private async Task<bool> ClaimAsync(StudioEmail row, CancellationToken cancellationToken)
        {
            if (context.Database.IsRelational())
            {
                var claimed = await context.StudioEmails
                    .Where(e => e.StudioEmailId == row.StudioEmailId && e.Status == StudioEmailStatuses.Pending)
                    .ExecuteUpdateAsync(set => set.SetProperty(e => e.Status, StudioEmailStatuses.Failed).SetProperty(e => e.Note, NotFinished), cancellationToken);
                if (claimed == 0)
                {
                    return false;
                }
                await context.Entry(row).ReloadAsync(cancellationToken);
                return true;
            }
            // The in-memory database tests run on has no conditional update; nothing is concurrent there
            if (row.Status != StudioEmailStatuses.Pending)
            {
                return false;
            }
            row.Status = StudioEmailStatuses.Failed;
            row.Note = NotFinished;
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }

        private async Task CloseAsync(StudioEmail row, string status, string? note, CancellationToken cancellationToken)
        {
            row.Status = status;
            row.Note = note;
            await context.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>What a due email needs to go: the values for its tags and a button, or why it should not go</summary>
    /// <param name="Note">Why it is waiting, when it was moved for a reason worth saying</param>
    /// <param name="HeldStay">The stay it is held for, when its owner is to be told now</param>
    public sealed record EmailReason(Dictionary<string, string>? Values = null, string? Skip = null, DateTimeOffset? MovedTo = null,
        Func<CancellationToken, Task<EmailButton?>>? Button = null, string? Note = null, StayBooking? HeldStay = null);

    /// <summary>
    /// Whether the reason for a due email still holds, checked at the moment it would be sent: the booking is
    /// still confirmed and still on that day, the inquiry hasn't been answered, the contract is still
    /// unsigned, the payment still unpaid.
    /// </summary>
    public static partial class StudioEmailReasons
    {
        public static async Task<EmailReason> CheckAsync(ElysianContext context, StudioEmail row, EmailStep step, DateTimeOffset now, string siteName, TimeZoneInfo zone,
            CancellationToken cancellationToken, bool holdArrival = false)
        {
            var values = StudioEmails.Values(siteName, row.ToName);
            switch (row.Trigger)
            {
                case EmailTriggers.InquiryReceived:
                {
                    var inquiry = await context.StudioInquiries.AsNoTracking().FirstOrDefaultAsync(i => i.InquiryId == row.InquiryId, cancellationToken);
                    if (inquiry == null || inquiry.IsSpam)
                    {
                        return new EmailReason(Skip: StudioEmailSweep.ReasonGone);
                    }
                    if (await context.StudioInquiryMessages.AnyAsync(m => m.InquiryId == inquiry.InquiryId, cancellationToken))
                    {
                        return new EmailReason(Skip: StudioEmailSweep.AlreadyAnswered);
                    }
                    return now - row.DueAt > TimeSpan.FromDays(2) ? new EmailReason(Skip: StudioEmailSweep.TooLate) : new EmailReason(values);
                }
                case EmailTriggers.SessionBefore or EmailTriggers.SessionAfter:
                {
                    var booking = await context.SessionBookings.AsNoTracking().FirstOrDefaultAsync(b => b.SessionBookingId == row.BookingId, cancellationToken);
                    if (booking == null || booking.Status != SessionBookingStatuses.Confirmed || (step.SessionProductId != null && step.SessionProductId != booking.ProductId))
                    {
                        return new EmailReason(Skip: StudioEmailSweep.ReasonGone);
                    }
                    var before = row.Trigger == EmailTriggers.SessionBefore;
                    var due = before ? booking.Start.AddDays(-step.Days) : booking.End.AddDays(step.Days);
                    if (due > now.AddMinutes(5))
                    {
                        // The session moved, or the step's days changed: it goes at its new time
                        return new EmailReason(MovedTo: due);
                    }
                    if (before ? booking.Start <= now : now - due > TimeSpan.FromDays(3))
                    {
                        return new EmailReason(Skip: StudioEmailSweep.TooLate);
                    }
                    return new EmailReason(values.WithSession(booking.SessionName, booking.Start, zone));
                }
                case EmailTriggers.StayBefore or EmailTriggers.StayCheckout or EmailTriggers.StayAfter:
                    return await CheckStayAsync(context, row, step, now, values, holdArrival, cancellationToken);
                case EmailTriggers.OrderAfter or EmailTriggers.AppointmentBefore or EmailTriggers.AppointmentAfter:
                    return await CheckOrderAsync(context, row, step, now, values, cancellationToken);
                case EmailTriggers.ChoicesDue:
                    return await CheckChoiceAsync(context, row, now, values, cancellationToken);
                default:
                    return await CheckDocumentAsync(context, row, step, now, values, zone, cancellationToken);
            }
        }
    }
}
