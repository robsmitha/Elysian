using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.ClientPortal;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.RichText;
using Elysian.Application.Features.Sites;
using Elysian.Application.Features.Stays;
using Elysian.Application.Features.Studio;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace Elysian.Application.Features.Contracts
{
    /// <summary>Where a stay's agreement stands, for Reservations</summary>
    /// <param name="Status">One of <see cref="ContractStatuses"/>, or "none" when there is none (or the last was withdrawn)</param>
    public sealed record StayAgreementState(Guid? ContractId, string Status);

    /// <summary>A guest's agreement, for their booking page</summary>
    /// <param name="Token">Opens it at <paramref name="Path"/>, for a couple of hours: a new one is made each time the page is read</param>
    public sealed record StayGuestAgreementModel(bool Signed, string Path, string Token)
    {
        public override string ToString() => $"{nameof(StayGuestAgreementModel)} {{ Signed = {Signed} }}";
    }

    /// <summary>The words a guest can read before they pay, with what isn't known yet said in plain words ("your check-in date")</summary>
    public sealed record PublishedStayAgreement(string Key, string Title, JsonElement Body);

    /// <summary>The stay a contract is about, as the owner's page names it</summary>
    public sealed record ContractStayModel(Guid Id, string Reference, string PropertyName, DateOnly CheckIn, DateOnly CheckOut, string GuestName);

    /// <summary>A property an agreement can be kept to</summary>
    public sealed record ContractPropertyModel(Guid Id, string Name);

    /// <summary>
    /// Rental agreements: a contract (<see cref="Contracts"/>) about a stay. What it can fill in, which of a
    /// site's wordings a stay gets, sending it by itself, and withdrawing it when the stay is called off. What
    /// freezes, how it is signed and what is recorded are the same as for every contract.
    /// </summary>
    public static class StayAgreements
    {
        public const string PropertyAddress = "property_address";
        public const string Guests = "guests";
        public const string Total = "total";
        public const string SecurityDeposit = "security_deposit";
        public const string CancellationTerms = "cancellation_terms";
        public const string HouseRules = "house_rules";

        public static readonly string[] Tags =
        [
            StudioEmails.GuestFullName, StudioEmails.SiteName, StudioEmails.PropertyName, PropertyAddress, StudioEmails.CheckIn, StudioEmails.CheckOut,
            StudioEmails.Nights, Guests, Total, SecurityDeposit, CancellationTerms, HouseRules, Contracts.Today,
        ];

        public static readonly RichTextOptions TemplateOptions = new(Tags, ContractTemplate.MaxBodyLength);

        public const string None = "none";
        public const string SampleName = "Rental agreement (sample)";

        /// <summary>Stands under a heading whose words only the owner can write. Nothing that still holds it can be sent.</summary>
        public const string Prompt = "[Write this part in your own words, or delete it and its heading.]";
        public const string StillToWrite = "A part of this is still waiting for your own words. Write it, or delete it and its heading.";

        public const string FromReservation = "Start an agreement from the reservation it is for.";
        public const string NotConfirmed = "An agreement goes with a confirmed stay, and this one isn't confirmed.";
        public const string AlreadyHas = "This stay already has an agreement. Withdraw it, or delete it if it was never sent, to make a new one.";
        public const string NoEmail = "This stay has no email address for its guest, so there is nowhere to send an agreement.";
        public const string NoProperty = "That property isn't here any more.";
        public const string PropertyHasOne = "Another agreement is already sent by itself for that. Turn that one off first.";
        public const string SettingsUnreadable = "This site's settings for stays can't be read, so nothing was changed.";

        /// <summary>
        /// Where a new site's wording starts: its headings, the details of the stay, and a line to replace
        /// under each heading that needs the owner's own terms. It makes no rule and claims nothing about the law.
        /// </summary>
        public static readonly string SampleBody = Sample();

        private static string Sample()
        {
            static JsonObject Words(string text) => new() { ["type"] = "text", ["text"] = text };
            static JsonObject Tag(string name) => new() { ["type"] = "mergeTag", ["attrs"] = new JsonObject { ["name"] = name } };
            static JsonObject Paragraph(params JsonNode[] inline) => new() { ["type"] = "paragraph", ["content"] = new JsonArray(inline) };
            static JsonObject Heading(int level, string text) =>
                new() { ["type"] = "heading", ["attrs"] = new JsonObject { ["level"] = level }, ["content"] = new JsonArray(Words(text)) };
            static JsonObject Line(string label, string tag) => Paragraph(Words($"{label}: "), Tag(tag));

            var doc = new JsonObject
            {
                ["type"] = "doc",
                ["content"] = new JsonArray(
                    // No heading of its own: its title is shown above it wherever it is read
                    Heading(3, "The property and the guest"),
                    Line("Property", StudioEmails.PropertyName), Line("Address", PropertyAddress), Line("Host", StudioEmails.SiteName), Line("Guest", StudioEmails.GuestFullName),
                    Line("Date", Contracts.Today),
                    Heading(3, "Dates and guests"),
                    Line("Check-in", StudioEmails.CheckIn), Line("Checkout", StudioEmails.CheckOut), Line("Nights", StudioEmails.Nights), Line("Guests", Guests),
                    Heading(3, "Payment and the security deposit"),
                    Line("Total", Total), Line("Security deposit", SecurityDeposit),
                    Heading(3, "Cancelling"),
                    Paragraph(Tag(CancellationTerms)),
                    Heading(3, "House rules"),
                    Paragraph(Tag(HouseRules)),
                    Heading(3, "Damage"),
                    Paragraph(Words(Prompt)),
                    Heading(3, "Entering the property during a stay"),
                    Paragraph(Words(Prompt)),
                    Heading(3, "If the property can’t be used"),
                    Paragraph(Words(Prompt))),
            };
            return RichText.RichText.Parse(JsonSerializer.Deserialize<JsonElement>(doc.ToJsonString()), RichTextPreset.Contract, TemplateOptions).Doc?.Json
                ?? throw new InvalidOperationException("The sample agreement is not a document a template may hold.");
        }

        /// <summary>
        /// A stay's details for its agreement. What was agreed when it was booked (who, which nights, the price,
        /// the deposit, the terms) comes from the booking's own copy; the address, the times of day and the
        /// house rules, which a booking keeps no copy of, are the property's as they are when the agreement is
        /// made, and don't change after that. A detail nobody has is left out, so its place still shows.
        /// </summary>
        public static Dictionary<string, string> Values(StayBooking booking, StayProperty? property, string siteName, DateTimeOffset now)
        {
            var zone = StudioEmailTimes.Find(property?.TimeZone) ?? TimeZoneInfo.Utc;
            var values = new Dictionary<string, string>
            {
                [StudioEmails.GuestFullName] = booking.GuestName,
                [StudioEmails.SiteName] = siteName,
                [Guests] = booking.Guests == 1 ? "1 guest" : $"{booking.Guests} guests",
                [Contracts.Today] = StudioEmails.Day(StudioEmailTimes.DayOf(now, zone)),
            }.WithStay(booking.PropertyName, booking.CheckIn, booking.CheckOut, property?.CheckInTime, property?.CheckOutTime);

            if (property != null)
            {
                if (StayGuests.AddressLines(property) is { Count: > 0 } address && !string.IsNullOrWhiteSpace(property.AddressLine1))
                {
                    values[PropertyAddress] = string.Join(", ", address);
                }
                values[HouseRules] = Sentences(string.Join('\n', property.RuleLines().Append(property.HouseRules ?? string.Empty)).Trim()) ?? "None.";
            }
            if (booking.TotalCents > 0)
            {
                values[Total] = StudioEmails.Money(booking.TotalCents);
            }
            // A deposit the owner took themselves is recorded as nothing to collect here: theirs to say what it was
            if (booking.SecurityDepositCents > 0)
            {
                values[SecurityDeposit] = StudioEmails.Money(booking.SecurityDepositCents);
            }
            else if (booking.OtherPaidCents == 0 || property is { SecurityDepositCents: 0 })
            {
                values[SecurityDeposit] = "None";
            }
            if (StayCancelTerms.Read(booking.CancelTermsJson) is { } terms)
            {
                values[CancellationTerms] = string.Join(' ', StayCancelTerms.Describe(terms));
            }
            return values;
        }

        /// <summary>Rules typed a line each, as sentences on one line: a detail filled in is always one line</summary>
        private static string? Sentences(string? text)
        {
            var lines = (text ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => line.TrimStart('-', '*', '•', ' ')).Where(line => line.Length > 0)
                .Select(line => line[^1] is '.' or '!' or '?' or ':' or ';' or ',' ? line : line + ".").ToList();
            return lines.Count == 0 ? null : string.Join(' ', lines);
        }

        /// <summary>The words a guest reads before booking: each detail not known yet, named</summary>
        private static Dictionary<string, string> PlainNames(string siteName, string? propertyName) => new()
        {
            [StudioEmails.GuestFullName] = "your name",
            [StudioEmails.SiteName] = siteName,
            [StudioEmails.PropertyName] = propertyName ?? "the place you book",
            [PropertyAddress] = "its full address",
            [StudioEmails.CheckIn] = "your check-in date",
            [StudioEmails.CheckOut] = "your checkout date",
            [StudioEmails.Nights] = "the number of nights",
            [Guests] = "the number of guests",
            [Total] = "the total for your stay",
            [SecurityDeposit] = "the security deposit for your stay",
            [CancellationTerms] = "The cancellation terms you book under.",
            [HouseRules] = "The property’s house rules.",
            [Contracts.Today] = "the day it is sent to you",
        };

        /// <summary>A wording's name as a guest reads it</summary>
        public static string TitleOf(ContractTemplate template)
        {
            var title = ContractParts.Line(template.Name.Replace("(sample)", string.Empty, StringComparison.OrdinalIgnoreCase)) ?? "Rental agreement";
            return title.Length > Contract.MaxTitleLength ? title[..Contract.MaxTitleLength] : title;
        }

        /// <summary>
        /// The wording a stay is sent by itself, or null. A property's own takes the place of the general one,
        /// and neither goes to a stay booked before it was switched on: that guest never saw it.
        /// </summary>
        public static ContractTemplate? TemplateFor(IEnumerable<ContractTemplate> templates, StayBooking booking) => templates
            .Where(t => t.SendOnBooking && !string.IsNullOrWhiteSpace(t.SignAs) && t.SendOnBookingSince <= booking.CreatedAt
                && (t.StayPropertyId == null || t.StayPropertyId == booking.StayPropertyId))
            .OrderBy(t => t.StayPropertyId == null).FirstOrDefault();

        /// <summary>Confirmed, with someone to write to, and not paid back in full. A test stay counts: its agreement is marked as a test.</summary>
        private static bool Stands(StayBooking booking) =>
            booking.Status == StayBookingStatuses.Confirmed && !string.IsNullOrWhiteSpace(booking.GuestEmail)
            && !(booking.PaidCents > 0 && booking.RefundedCents >= booking.PaidCents);

        /// <summary>Whether the site has its guests' part of the admin app right now, which agreements are part of</summary>
        public static Task<bool> HasStudioAsync(this ElysianContext context, CancellationToken cancellationToken) =>
            context.TenantModules.AnyAsync(m => m.ModuleKey == ModuleNames.Studio && (m.Status == TenantModuleStatus.Active || m.Status == TenantModuleStatus.Trial), cancellationToken);

        /// <summary>An agreement for a stay, filled in and not yet kept or sent. Its guest is among the site's people, unless the stay is a test.</summary>
        internal static async Task<Contract> DraftAsync(ElysianContext context, StayBooking booking, ContractTemplate? template, string siteName, DateTimeOffset now,
            CancellationToken cancellationToken)
        {
            var property = await context.StayProperties.AsNoTracking().FirstOrDefaultAsync(p => p.StayPropertyId == booking.StayPropertyId, cancellationToken);
            var contactId = booking.IsTest ? Guid.Empty
                : (await context.SeeContactAsync(new SeenContact(booking.GuestName, booking.GuestEmail!, booking.GuestPhone, StudioContactSources.Stay, IsClient: true, booking.CreatedAt),
                    cancellationToken)).ContactId;
            var body = template == null ? null : Contracts.BodyOf(template.Body);
            return new Contract
            {
                ContractId = Guid.NewGuid(),
                ContactId = contactId,
                StayBookingId = booking.StayBookingId,
                IsTest = booking.IsTest,
                Title = template == null ? "Rental agreement" : TitleOf(template),
                Body = body == null ? string.Empty
                    : RichText.RichText.Fill(body, Values(booking, property, siteName, now).ToDictionary(v => v.Key, v => v.Value.Trim())).Json,
                // The guest as they booked, which is who signs: a name kept from an earlier visit may be someone else's
                ClientName = booking.GuestName.Length > 100 ? booking.GuestName[..100] : booking.GuestName,
                ClientEmail = booking.GuestEmail,
                Status = ContractStatuses.Draft,
            };
        }

        private static string Dates(StayBooking booking) => $"{StudioEmails.Day(booking.CheckIn)} to {StudioEmails.Day(booking.CheckOut)}";

        internal static OutgoingEmail Invite(Contract contract, StayBooking booking, string siteName, string url, string? replyTo)
        {
            var email = StudioEmails.Build(contract.ClientEmail!, $"{siteName} sent you an agreement to sign",
                $"Hi {StudioEmails.FirstName(contract.ClientName!)},\n\nHere is the agreement for your stay at {booking.PropertyName}, {Dates(booking)}: {contract.Title}.\n\nPlease read it and sign it. It takes a couple of minutes, and you will be emailed a copy once it is signed.",
                new EmailButton("Read and sign", url), replyTo,
                $"The link works for {Contract.DaysToSign} days and is only for you. Please don't forward it.");
            return contract.IsTest ? TestMarks.Mark(email, TestMarks.AgreementLine) : email;
        }

        /// <summary>
        /// Part of the studio sweep: sends an agreement to each guest whose stay has been confirmed since it
        /// was switched on and who hasn't been sent one. The contract row, which names the stay, is what says one
        /// was sent, and its unique index is what stops two sweeps sending two.
        /// </summary>
        internal static async Task<string> SendDueAsync(ElysianContext context, IEmailService emailService, string siteName, string? replyTo, DateTimeOffset now, int maxARun,
            ILogger logger, CancellationToken cancellationToken)
        {
            var templates = await context.ContractTemplates.AsNoTracking().Where(t => t.SendOnBooking).ToListAsync(cancellationToken);
            var since = templates.Min(t => t.SendOnBookingSince);
            if (since == null)
            {
                return "no agreement is sent by itself";
            }
            if (await context.PrimaryUrlAsync(cancellationToken) is not { } site)
            {
                return "the site has no address";
            }

            // Booked since the first was switched on, still to come (a day's grace covers every time zone), and with none of any kind
            var today = DateOnly.FromDateTime(now.UtcDateTime).AddDays(-1);
            var bookings = (await context.StayBookings.AsNoTracking()
                    .Where(b => b.Status == StayBookingStatuses.Confirmed && b.GuestEmail != null && b.CreatedAt >= since && b.CheckIn >= today
                        // One withdrawn because the stay changed is sent again; one the owner withdrew is not
                        && !context.Contracts.Any(c => c.StayBookingId == b.StayBookingId && !(c.Status == ContractStatuses.Void && b.ChangedAt != null && c.VoidedAt == b.ChangedAt)))
                    .OrderBy(b => b.CreatedAt).ToListAsync(cancellationToken))
                .Where(Stands).Select(b => (Booking: b, Template: TemplateFor(templates, b))).Where(b => b.Template != null).Take(maxARun).ToList();
            var (sent, drafts, failed) = (0, 0, 0);

            foreach (var (booking, template) in bookings)
            {
                try
                {
                    var contract = await DraftAsync(context, booking, template, siteName, now, cancellationToken);
                    var ready = Contracts.BodyProblem(contract.Body, forTemplate: false) == null;
                    var token = string.Empty;
                    if (ready)
                    {
                        Freeze(contract, template!.SignAs!, now);
                        token = context.NewLink(ClientLinkKinds.Contract, contract.ContractId, now.AddDays(Contract.DaysToSign));
                    }
                    // Kept first: the row is the claim. Of two sweeps at once only one keeps it, so only one sends.
                    context.Contracts.Add(contract);
                    await context.SaveChangesAsync(cancellationToken);

                    if (!ready)
                    {
                        drafts++;
                        await TellOwnerOfDraftAsync(emailService, replyTo, booking, logger, cancellationToken);
                        continue;
                    }
                    try
                    {
                        await emailService.SendAsync(Invite(contract, booking, siteName, $"{site}{context.PagePath(StudioPartNames.Contracts)}#{token}", replyTo), cancellationToken);
                        sent++;
                    }
                    catch
                    {
                        // It never left, so it isn't recorded, and the next sweep tries again
                        await ForgetAsync(context, contract);
                        throw;
                    }
                }
                catch (TooManyRequestsException)
                {
                    // The site's emails for the day are used up: the rest wait for the next run
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    failed++;
                    // Nothing of this one is left to fail the next one's save
                    foreach (var entry in context.ChangeTracker.Entries().Where(e => e.State is EntityState.Added or EntityState.Deleted or EntityState.Modified).ToList())
                    {
                        entry.State = EntityState.Detached;
                    }
                    logger.LogError(ex, "A stay's agreement couldn't be sent; it is tried again at the next sweep");
                }
            }
            return bookings.Count == 0 ? "no agreements to send" : $"{sent} agreement(s) sent, {drafts} left as drafts, {failed} failed";
        }

        private static async Task ForgetAsync(ElysianContext context, Contract contract)
        {
            // Not cancelled with the run: a row left behind would say the guest was sent something they weren't
            context.ClientLinks.RemoveRange(await context.ClientLinks.Where(l => l.Kind == ClientLinkKinds.Contract && l.RefId == contract.ContractId).ToListAsync(CancellationToken.None));
            context.Contracts.Remove(contract);
            await context.SaveChangesAsync(CancellationToken.None);
        }

        /// <summary>Signed for the owner, and its words frozen</summary>
        internal static void Freeze(Contract contract, string ownerName, DateTimeOffset now)
        {
            contract.OwnerName = ownerName;
            contract.Body = Contracts.BodyOf(contract.Body)!.Json;
            contract.BodyHash = Contracts.Hash(contract.Body);
            contract.SentAt = now;
            contract.Status = ContractStatuses.Sent;
        }

        private static async Task TellOwnerOfDraftAsync(IEmailService emailService, string? owner, StayBooking booking, ILogger logger, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(owner))
            {
                return;
            }
            try
            {
                var email = StudioEmails.Build(owner, $"An agreement needs finishing: {booking.GuestName}",
                    $"The agreement for {booking.GuestName}'s stay at {booking.PropertyName}, {Dates(booking)}, has something in it that couldn't be filled in, so it wasn't sent.\n\nIt is waiting as a draft under Guests, Agreements. Finish it there and send it.",
                    null, null);
                await emailService.SendAsync(booking.IsTest ? TestMarks.Mark(email, TestMarks.AgreementLine) : email, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "The owner couldn't be told that an agreement is waiting as a draft");
            }
        }

        /// <summary>
        /// A stay was called off: an agreement nobody has signed goes with it, and its link closes. One that was
        /// signed is kept. Never throws: the stay is already cancelled, and an unsigned agreement to a
        /// cancelled stay doesn't open in any case.
        /// </summary>
        public static async Task WithdrawAgreementAsync(this ElysianContext context, StayBooking booking, DateTimeOffset now, ILogger? logger, CancellationToken cancellationToken)
        {
            Contract? contract = null;
            try
            {
                contract = await context.Contracts.FirstOrDefaultAsync(c => c.StayBookingId == booking.StayBookingId
                    && c.Status != ContractStatuses.Signed && c.Status != ContractStatuses.Void, cancellationToken);
                if (contract == null)
                {
                    return;
                }
                contract.Status = ContractStatuses.Void;
                contract.VoidedAt = now;
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Signed in the same moment, most likely, and then it is kept
                if (contract != null)
                {
                    context.Entry(contract).State = EntityState.Detached;
                }
                logger?.LogWarning(ex, "The agreement of stay {Reference} wasn't withdrawn with it", booking.Reference);
            }
        }

        /// <summary>Whether a stay's agreement is out, or about to be, and not signed. One the owner withdrew and didn't replace is not waited for.</summary>
        public static async Task<bool> AwaitsSignatureAsync(this ElysianContext context, StayBooking booking, CancellationToken cancellationToken)
        {
            var statuses = await context.Contracts.AsNoTracking().Where(c => c.StayBookingId == booking.StayBookingId).Select(c => c.Status).ToListAsync(cancellationToken);
            return statuses.Count > 0
                ? !statuses.Contains(ContractStatuses.Signed) && statuses.Any(s => s != ContractStatuses.Void)
                : TemplateFor(await context.ContractTemplates.AsNoTracking().Where(t => t.SendOnBooking).ToListAsync(cancellationToken), booking) != null;
        }

        /// <summary>Stays with where each one's agreement stands. On a site without the guests' part they are as they were.</summary>
        public static async Task<IReadOnlyList<StayBookingModel>> WithAgreementsAsync(this ElysianContext context, IReadOnlyList<StayBookingModel> stays, CancellationToken cancellationToken)
        {
            if (stays.Count == 0 || !await context.HasStudioAsync(cancellationToken))
            {
                return stays;
            }
            var ids = stays.Select(s => s.Id).ToList();
            var states = (await context.Contracts.AsNoTracking().Where(c => c.StayBookingId != null && c.Status != ContractStatuses.Void && ids.Contains(c.StayBookingId.Value))
                    .Select(c => new { c.StayBookingId, c.ContractId, c.Status }).ToListAsync(cancellationToken))
                .ToDictionary(c => c.StayBookingId!.Value, c => new StayAgreementState(c.ContractId, c.Status));
            return [.. stays.Select(s => s with { Agreement = states.GetValueOrDefault(s.Id) ?? new StayAgreementState(null, None) })];
        }

        /// <summary>
        /// The agreement a guest's booking page offers, with a new short link to it, saved here. None while it
        /// is a draft, was withdrawn, or the stay was called off before it was signed.
        /// </summary>
        public static async Task<StayGuestAgreementModel?> GuestAgreementAsync(this ElysianContext context, StayBooking booking, DateTimeOffset now, CancellationToken cancellationToken)
        {
            if (booking.Status is not (StayBookingStatuses.Confirmed or StayBookingStatuses.Cancelled))
            {
                return null;
            }
            var contract = await context.Contracts.AsNoTracking().FirstOrDefaultAsync(c => c.StayBookingId == booking.StayBookingId
                && (c.Status == ContractStatuses.Sent || c.Status == ContractStatuses.Viewed || c.Status == ContractStatuses.Signed), cancellationToken);
            var signed = contract?.Status == ContractStatuses.Signed;
            if (contract == null || (!signed && booking.Status != StayBookingStatuses.Confirmed) || !await context.HasStudioAsync(cancellationToken))
            {
                return null;
            }
            var token = context.NewLink(ClientLinkKinds.Contract, contract.ContractId, now.AddHours(ClientPortals.HoursItemLinkWorks));
            await context.SaveChangesAsync(cancellationToken);
            return new StayGuestAgreementModel(signed, context.PagePath(StudioPartNames.Contracts), token);
        }

        /// <summary>The wordings guests may read before they book: those sent by themselves, one for each property that has its own and one for the rest</summary>
        public static async Task<IReadOnlyList<(Guid? PropertyId, PublishedStayAgreement Words)>> PublishedAgreementsAsync(this ElysianContext context, CancellationToken cancellationToken)
        {
            var templates = await context.ContractTemplates.AsNoTracking().Where(t => t.SendOnBooking).OrderBy(t => t.StayPropertyId).ToListAsync(cancellationToken);
            if (templates.Count == 0 || !await context.HasStudioAsync(cancellationToken))
            {
                return [];
            }
            var names = await context.StayProperties.AsNoTracking().Select(p => new { p.StayPropertyId, p.Name, p.Slug }).ToDictionaryAsync(p => p.StayPropertyId, cancellationToken);
            var tenant = context.TenantInfo as ElysianTenantInfo;
            var siteName = string.IsNullOrWhiteSpace(tenant?.Name) ? tenant?.Identifier ?? string.Empty : tenant.Name.Trim();
            return
            [
                .. from template in templates
                   let property = template.StayPropertyId is { } id ? names.GetValueOrDefault(id) : null
                   let body = Contracts.BodyOf(template.Body)
                   where body != null && (template.StayPropertyId == null || property != null)
                   select (template.StayPropertyId, new PublishedStayAgreement(property?.Slug ?? "all", TitleOf(template),
                       RichText.RichText.ElementOf(RichText.RichText.Fill(body, PlainNames(siteName, property?.Name)))!.Value)),
            ];
        }
    }

    /// <summary>
    /// Starts an agreement for one stay as a draft, from one of the site's wordings with the stay's details
    /// filled in. For a stay booked before agreements were switched on, one the owner entered, or to replace one
    /// that was withdrawn.
    /// </summary>
    /// <param name="TemplateId">Left out, the wording that property uses</param>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record CreateStayAgreementCommand(Guid StayBookingId, Guid? TemplateId = null) : IRequest<ContractModel>;

    public class CreateStayAgreementCommandHandler(ElysianContext context, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider)
        : IRequestHandler<CreateStayAgreementCommand, ContractModel>
    {
        public async Task<ContractModel> Handle(CreateStayAgreementCommand request, CancellationToken cancellationToken)
        {
            // Only this site's: the tenant filter leaves out everyone else's
            var booking = await context.StayBookings.AsNoTracking().FirstOrDefaultAsync(b => b.StayBookingId == request.StayBookingId, cancellationToken)
                ?? throw new NotFoundException(StayBookings.NotFound);
            if (booking.Status != StayBookingStatuses.Confirmed)
            {
                throw new ConflictException(StayAgreements.NotConfirmed);
            }
            if (string.IsNullOrWhiteSpace(booking.GuestEmail))
            {
                throw new ConflictException(StayAgreements.NoEmail);
            }
            if (await context.Contracts.AnyAsync(c => c.StayBookingId == booking.StayBookingId && c.Status != ContractStatuses.Void, cancellationToken))
            {
                throw new ConflictException(StayAgreements.AlreadyHas);
            }

            var templates = await context.ContractTemplates.AsNoTracking().ToListAsync(cancellationToken);
            var template = request.TemplateId is { } id
                ? templates.FirstOrDefault(t => t.TemplateId == id) ?? throw new ConflictException(context.ContractWords(Contracts.TemplateNotFound))
                : templates.Where(t => t.StayPropertyId == null || t.StayPropertyId == booking.StayPropertyId)
                    .OrderBy(t => t.StayPropertyId == null).ThenByDescending(t => t.SendOnBooking).ThenBy(t => t.CreatedAt).FirstOrDefault();

            var contract = await StayAgreements.DraftAsync(context, booking, template, multiTenantContextAccessor.SiteName(), timeProvider.GetUtcNow(), cancellationToken);
            context.Contracts.Add(contract);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // The sweep, or another press of the button, made one in the same moment
                context.Entry(contract).State = EntityState.Detached;
                if (await context.Contracts.AnyAsync(c => c.StayBookingId == booking.StayBookingId && c.Status != ContractStatuses.Void, cancellationToken))
                {
                    throw new ConflictException(StayAgreements.AlreadyHas);
                }
                throw;
            }
            return await context.ToContractModelAsync(contract, cancellationToken);
        }
    }

    /// <summary>
    /// Whether the email before check-in waits until the agreement is signed. Kept with the site's other
    /// settings for stays; it holds nothing about a booking or its money.
    /// </summary>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record SetArrivalHoldCommand(bool Hold) : IRequest<ContractsModel>;

    public class SetArrivalHoldCommandHandler(ElysianContext context, IMemoryCache cache, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor)
        : IRequestHandler<SetArrivalHoldCommand, ContractsModel>
    {
        public async Task<ContractsModel> Handle(SetArrivalHoldCommand request, CancellationToken cancellationToken)
        {
            if (context.PlatformKey() != PlatformNames.Stays)
            {
                throw new ConflictException("This site has no stays.");
            }
            await BookingSettingsWriter.WriteSectionAsync(context, cache, multiTenantContextAccessor, StaySettings.SectionName,
                new Dictionary<string, JToken> { [nameof(StaySettings.HoldArrivalUntilSigned)] = request.Hold }, StayAgreements.SettingsUnreadable, cancellationToken);
            return await context.ToContractsModelAsync(cancellationToken, request.Hold);
        }
    }
}
