using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Shop;
using Elysian.Application.Features.Sites;
using Elysian.Application.Features.Stays;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Studio.Commands
{
    /// <param name="Key">What a note is saved under, or null for an email that takes none</param>
    public sealed record AlwaysEmailModel(string Label, string When, string? Key);

    /// <param name="PlaceId">The property or location it is for, or null for all of them</param>
    public sealed record EmailNoteModel(string Email, Guid? PlaceId, string Text);

    public sealed record EmailNotePlaceModel(Guid Id, string Name);

    /// <param name="Emails">What the site always sends. Empty on a kind of site whose emails take no notes.</param>
    /// <param name="Places">The site's properties or locations</param>
    public sealed record EmailNotesModel(IReadOnlyList<AlwaysEmailModel> Emails, IReadOnlyList<EmailNoteModel> Notes, IReadOnlyList<EmailNotePlaceModel> Places, string? TestTo);

    /// <summary>The site's side of the notes: which emails take one, and which places it has</summary>
    public class EmailNoteSite(ElysianContext context, StudioEmailSite site, ITenantModuleService modules, ITenantSettings<ResendSettings> resendSettings)
    {
        public const string NotOffered = "That email doesn't take a note on this site.";
        public const string NoSuchPlace = "That isn't on your site any more. Choose another.";

        public string Platform => site.Platform;

        public async Task<IReadOnlyList<AlwaysEmail>> EmailsAsync(CancellationToken cancellationToken) =>
            EmailNotes.For(site.Platform, await modules.GetActiveModulesAsync(cancellationToken));

        public async Task<IReadOnlyList<EmailNotePlaceModel>> PlacesAsync(CancellationToken cancellationToken) => site.Platform switch
        {
            PlatformNames.Stays => await context.StayProperties.AsNoTracking().OrderBy(p => p.SortOrder).ThenBy(p => p.CreatedAt)
                .Select(p => new EmailNotePlaceModel(p.StayPropertyId, p.Name)).ToListAsync(cancellationToken),
            PlatformNames.Shop => await context.BusinessLocations.AsNoTracking().OrderBy(l => l.SortOrder).ThenBy(l => l.CreatedAt)
                .Select(l => new EmailNotePlaceModel(l.BusinessLocationId, l.Name)).ToListAsync(cancellationToken),
            _ => [],
        };

        /// <summary>Refuses an email this site doesn't send, and a place that isn't its own</summary>
        public async Task<EmailNotePlaceModel?> CheckAsync(string? email, Guid? placeId, CancellationToken cancellationToken)
        {
            if (email == null || !(await EmailsAsync(cancellationToken)).Any(e => e.Note == email))
            {
                throw new ConflictException(NotOffered);
            }
            return placeId == null ? null : (await PlacesAsync(cancellationToken)).FirstOrDefault(p => p.Id == placeId) ?? throw new ConflictException(NoSuchPlace);
        }

        public async Task<EmailNotesModel> ToModelAsync(CancellationToken cancellationToken)
        {
            var emails = await EmailsAsync(cancellationToken);
            var places = await PlacesAsync(cancellationToken);
            // A note for a place that has gone is kept and not listed: nothing is sent about it
            var notes = (await context.EmailNotes.AsNoTracking().OrderBy(n => n.CreatedAt).ToListAsync(cancellationToken))
                .Where(n => emails.Any(e => e.Note == n.Email) && (n.PlaceId == null || places.Any(p => p.Id == n.PlaceId)));
            return new EmailNotesModel([.. emails.Select(e => new AlwaysEmailModel(e.Label, e.When, e.Note))], [.. notes.Select(n => new EmailNoteModel(n.Email, n.PlaceId, n.Text))],
                places, await context.OwnerAddressAsync(resendSettings.Value, cancellationToken));
        }
    }

    /// <summary>The emails the site always sends, and the notes its owner has added to them</summary>
    [Authorize(Policy = PolicyNames.ClientRead)]
    public record GetEmailNotesQuery : IRequest<EmailNotesModel>;

    public class GetEmailNotesQueryHandler(EmailNoteSite site) : IRequestHandler<GetEmailNotesQuery, EmailNotesModel>
    {
        public Task<EmailNotesModel> Handle(GetEmailNotesQuery request, CancellationToken cancellationToken) => site.ToModelAsync(cancellationToken);
    }

    /// <summary>Keeps the note on one email, for one place or for all of them. An empty one takes it away.</summary>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record SaveEmailNoteCommand(string? Email, Guid? PlaceId, string? Text) : IRequest<EmailNotesModel>;

    public class SaveEmailNoteCommandValidator : AbstractValidator<SaveEmailNoteCommand>
    {
        public SaveEmailNoteCommandValidator() => RuleFor(v => v.Text).Custom((text, validation) =>
        {
            if (EmailNotes.Problem(text) is { } problem)
            {
                validation.AddFailure("text", problem);
            }
        });
    }

    public class SaveEmailNoteCommandHandler(ElysianContext context, EmailNoteSite site) : IRequestHandler<SaveEmailNoteCommand, EmailNotesModel>
    {
        public const string SavedTwice = "This note was changed somewhere else just now. Look at it again and save once more.";

        public async Task<EmailNotesModel> Handle(SaveEmailNoteCommand request, CancellationToken cancellationToken)
        {
            await site.CheckAsync(request.Email, request.PlaceId, cancellationToken);
            var note = await context.EmailNotes.FirstOrDefaultAsync(n => n.Email == request.Email && n.PlaceId == request.PlaceId, cancellationToken);
            if (EmailNotes.Clean(request.Text) is { } text)
            {
                if (note == null)
                {
                    note = new EmailNote { EmailNoteId = Guid.NewGuid(), Email = request.Email!, PlaceId = request.PlaceId };
                    context.EmailNotes.Add(note);
                }
                note.Text = text;
            }
            else if (note != null)
            {
                context.EmailNotes.Remove(note);
            }
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Two people adding the first note at the same moment: the database keeps one
                throw new ConflictException(SavedTwice);
            }
            return await site.ToModelAsync(cancellationToken);
        }
    }

    /// <summary>Sends the owner one of the emails as a guest or a customer would get it, about a made-up booking, with the note on the screen</summary>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record SendTestEmailNoteCommand(string? Email, Guid? PlaceId, string? Text) : IRequest<bool>;

    public class SendTestEmailNoteCommandValidator : AbstractValidator<SendTestEmailNoteCommand>
    {
        public SendTestEmailNoteCommandValidator() => RuleFor(v => v.Text).Custom((text, validation) =>
        {
            if (EmailNotes.Problem(text) is { } problem)
            {
                validation.AddFailure("text", problem);
            }
        });
    }

    public class SendTestEmailNoteCommandHandler(ElysianContext context, EmailNoteSite site, IEmailService emailService, ITenantSettings<ResendSettings> resendSettings,
        ITenantSettings<BookingSettings> bookingSettings, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider)
        : IRequestHandler<SendTestEmailNoteCommand, bool>
    {
        public async Task<bool> Handle(SendTestEmailNoteCommand request, CancellationToken cancellationToken)
        {
            var place = await site.CheckAsync(request.Email, request.PlaceId, cancellationToken) ?? (await site.PlacesAsync(cancellationToken)).FirstOrDefault();
            var to = await context.OwnerAddressAsync(resendSettings.Value, cancellationToken) ?? throw new ConflictException(SendTestEmailStepCommandHandler.NoAddress);
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!;
            var siteName = string.IsNullOrWhiteSpace(tenant.Name) ? tenant.Identifier! : tenant.Name.Trim();
            var notes = EmailNotes.Clean(request.Text) is { } text ? new Dictionary<string, string> { [request.Email!] = text } : EmailNotes.None;
            var email = Sample(request.Email!, place?.Name, to, siteName, notes, bookingSettings.Value, timeProvider.GetUtcNow());
            await emailService.SendAsync(email with { To = to, Subject = $"[Test] {email.Subject}", IdempotencyKey = null }, cancellationToken);
            return true;
        }

        private static OutgoingEmail Sample(string email, string? place, string to, string siteName, IReadOnlyDictionary<string, string> notes, BookingSettings settings, DateTimeOffset now)
        {
            if (email == NotedEmails.StayConfirmed)
            {
                var checkIn = DateOnly.FromDateTime(now.UtcDateTime).AddDays(21);
                var stay = new StayEmails.Details(siteName, place ?? "The Lake Cabin", checkIn, checkIn.AddDays(4), new TimeOnly(15, 0), new TimeOnly(11, 0), 2, "SAMPLE", 87500, 87500,
                    "Alex Morgan", to, null, null) { Notes = notes };
                return StayEmails.GuestConfirmed(stay, null, settings);
            }

            var service = email is NotedEmails.AppointmentBooked or NotedEmails.AppointmentReminder;
            var start = new DateTimeOffset(now.UtcDateTime.Date.AddDays(2).AddHours(14), TimeSpan.Zero);
            var order = new ShopOrder
            {
                ShopOrderId = Guid.NewGuid(), Number = 1042, LocationName = place ?? "Main Street", TimeZone = "UTC", Status = ShopOrderStatuses.New,
                Method = service ? ShopMethods.Service : ShopMethods.Pickup, ServiceAt = service ? ShopServicePlaces.Shop : null, CustomerName = "Alex Morgan", CustomerEmail = to,
                WindowStart = start, WindowEnd = start.AddMinutes(30), SubtotalCents = 4000, TotalCents = 4000, PaidCents = 4000,
                Lines = [new ShopOrderLine { ShopOrderLineId = Guid.NewGuid(), Name = service ? "A sample service" : "A sample item", Quantity = 1, UnitCents = 4000, TotalCents = 4000 }],
            };
            var details = ShopEmails.Details.From(order, siteName) with { Notes = notes };
            return email switch
            {
                NotedEmails.OrderReady => ShopEmails.CustomerReady(details, order.ShopOrderId, null, settings),
                NotedEmails.AppointmentReminder => ShopEmails.CustomerReminder(details, order.ShopOrderId, null, settings),
                _ => ShopEmails.CustomerReceived(details, order.ShopOrderId, null, waits: false, settings),
            };
        }
    }
}
