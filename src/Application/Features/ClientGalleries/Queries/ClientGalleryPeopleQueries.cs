using System.Globalization;
using System.Text;
using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.ClientGalleries.Queries
{
    /// <summary>
    /// Finding and showing the people and records of a gallery for the admin requests. Every lookup names the
    /// gallery as well as the row, through the tenant's own context: another site's contact or gift is not
    /// found, and neither is one of this site's other galleries.
    /// </summary>
    public static class ClientGalleryPeople
    {
        public const string NoContact = "No matching contact found in this gallery. The ID may be incorrect, or the contact has been removed.";
        public const string NoGrant = "No matching gift found in this gallery. The ID may be incorrect, or it has been removed.";

        public const int DefaultPage = 50;
        public const int MaxPage = 200;

        /// <exception cref="NotFoundException">The gallery has no such contact</exception>
        public static async Task<ClientGalleryContact> RequireContactAsync(this ElysianContext context, Guid galleryId, Guid contactId, CancellationToken cancellationToken) =>
            await context.ClientGalleryContacts.FirstOrDefaultAsync(c => c.ContactId == contactId && c.GalleryId == galleryId, cancellationToken)
                ?? throw new NotFoundException(NoContact);

        /// <exception cref="NotFoundException">The gallery has no such gift</exception>
        public static async Task<ClientGalleryDownloadGrant> RequireGrantAsync(this ElysianContext context, Guid galleryId, Guid grantId, CancellationToken cancellationToken) =>
            await context.ClientGalleryDownloadGrants.FirstOrDefaultAsync(g => g.GrantId == grantId && g.GalleryId == galleryId, cancellationToken)
                ?? throw new NotFoundException(NoGrant);

        public static ClientGalleryGrantModel ToModel(this ClientGalleryDownloadGrant grant, int? left = null) =>
            new(grant.GrantId, grant.Email, grant.Count, grant.Source, grant.Reference, grant.CreatedAt, left);

        public static async Task<ClientGalleryContactModel> ToContactModelAsync(this ElysianContext context, ClientGalleryContact contact, CancellationToken cancellationToken) =>
            (await context.ToContactModelsAsync(contact.GalleryId, [contact], cancellationToken))[0];

        /// <summary>
        /// Contacts with what is known of each from elsewhere: the newest invitation sent to them, and when the
        /// visitor with their address last proved it and was last seen
        /// </summary>
        public static async Task<IReadOnlyList<ClientGalleryContactModel>> ToContactModelsAsync(this ElysianContext context, Guid galleryId,
            IReadOnlyCollection<ClientGalleryContact> contacts, CancellationToken cancellationToken)
        {
            if (contacts.Count == 0)
            {
                return [];
            }

            var invited = (await context.ClientGalleryEmails.AsNoTracking()
                    .Where(e => e.GalleryId == galleryId && e.Kind == ClientGalleryEmailKinds.Invitation && e.ContactId != null && e.SentAt != null)
                    .GroupBy(e => e.ContactId!.Value)
                    .Select(g => new { ContactId = g.Key, At = g.Max(e => e.SentAt) })
                    .ToListAsync(cancellationToken))
                .ToDictionary(x => x.ContactId, x => x.At);
            var seen = (await context.ClientGalleryVisitors.AsNoTracking()
                    .Where(v => v.GalleryId == galleryId && v.Email != null)
                    .Select(v => new { v.Email, v.LastSeenAt })
                    .ToListAsync(cancellationToken))
                .ToDictionary(x => x.Email!, x => x.LastSeenAt);
            var verified = (await context.ClientGalleryActivities.AsNoTracking()
                    .Where(a => a.GalleryId == galleryId && a.Kind == ClientGalleryActivityKinds.Verified && a.Email != null)
                    .GroupBy(a => a.Email!)
                    .Select(g => new { Email = g.Key, At = g.Max(a => a.At) })
                    .ToListAsync(cancellationToken))
                .ToDictionary(x => x.Email, x => x.At);

            return [.. contacts.Select(c => new ClientGalleryContactModel(c.ContactId, c.Name, c.Email, c.Phone, c.Role,
                invited.GetValueOrDefault(c.ContactId),
                verified.TryGetValue(c.Email, out var at) ? at : null,
                seen.TryGetValue(c.Email, out var last) ? last : null))];
        }

        /// <summary>
        /// Every registered visitor of a gallery with what a limit counts for each, newest first
        /// </summary>
        /// <param name="take">The most to return, or null for all of them</param>
        public static async Task<IReadOnlyList<ClientGalleryVisitorItemModel>> RegisteredVisitorsAsync(this ElysianContext context, ClientGallery gallery, int? take,
            CancellationToken cancellationToken)
        {
            var query = context.ClientGalleryVisitors.AsNoTracking()
                .Where(v => v.GalleryId == gallery.GalleryId && v.Email != null)
                .OrderByDescending(v => v.RegisteredAt).ThenByDescending(v => v.FirstSeenAt);
            var visitors = await (take is int most ? query.Take(most) : query).ToListAsync(cancellationToken);
            if (visitors.Count == 0)
            {
                return [];
            }

            // Three grouped reads for the whole list, not three per visitor
            var contacts = (await context.ClientGalleryContacts.AsNoTracking().Where(c => c.GalleryId == gallery.GalleryId).Select(c => c.Email)
                .ToListAsync(cancellationToken)).ToHashSet();
            var downloaded = (await context.ClientGalleryDownloads.AsNoTracking()
                    .Where(d => d.GalleryId == gallery.GalleryId && d.Kind == ClientGalleryDownloadKinds.Photo && d.Email != null && d.MediaId != null)
                    .Select(d => new { d.Email, d.MediaId })
                    .Distinct()
                    .ToListAsync(cancellationToken))
                .GroupBy(d => d.Email!).ToDictionary(g => g.Key, g => g.Count());
            var gifted = (await context.ClientGalleryDownloadGrants.AsNoTracking()
                    .Where(g => g.GalleryId == gallery.GalleryId)
                    .GroupBy(g => g.Email)
                    .Select(g => new { Email = g.Key, Count = g.Sum(x => x.Count) })
                    .ToListAsync(cancellationToken))
                .ToDictionary(g => g.Email, g => g.Count);

            return [.. visitors.Select(v =>
            {
                var used = downloaded.GetValueOrDefault(v.Email!);
                var gifts = gifted.GetValueOrDefault(v.Email!);
                return new ClientGalleryVisitorItemModel(v.VisitorId, v.Email!, v.Name, v.IsContact && contacts.Contains(v.Email!), v.RegisteredAt,
                    v.FirstSeenAt, v.LastSeenAt, used, gallery.Downloads.Limit, gifts, ClientGalleryAccess.Left(gallery.Downloads, used, gifts));
            })];
        }

        /// <summary>
        /// A page size from what was asked: 1 to 200, 50 when nothing was
        /// </summary>
        public static int PageSize(int? take) => Math.Clamp(take ?? DefaultPage, 1, MaxPage);

        /// <summary>A cursor is the id of the last row of the page before; anything else reads as "from the newest"</summary>
        public static long? Cursor(string? before) =>
            long.TryParse(before, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;

        public static string Id(long id) => id.ToString(CultureInfo.InvariantCulture);

        public static void Paging<T>(IRuleBuilder<T, string?> before, IRuleBuilder<T, int?> take)
        {
            before.Must(b => string.IsNullOrEmpty(b) || Cursor(b) != null).WithMessage("That is not a place in the list.");
            take.Must(t => t is null or (>= 1 and <= MaxPage)).WithMessage("Ask for between 1 and 200 at a time.");
        }
    }

    /// <summary>
    /// A gallery's contact list, by name
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryContactsQuery(Guid GalleryId) : IRequest<ClientGalleryContactsModel>;

    public class GetClientGalleryContactsQueryHandler(ElysianContext context) : IRequestHandler<GetClientGalleryContactsQuery, ClientGalleryContactsModel>
    {
        public async Task<ClientGalleryContactsModel> Handle(GetClientGalleryContactsQuery request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var contacts = await context.ClientGalleryContacts.AsNoTracking()
                .Where(c => c.GalleryId == gallery.GalleryId)
                .OrderBy(c => c.Name).ThenBy(c => c.Email)
                .ToListAsync(cancellationToken);
            return new ClientGalleryContactsModel(await context.ToContactModelsAsync(gallery.GalleryId, contacts, cancellationToken));
        }
    }

    /// <summary>
    /// The visitors who gave an email address, newest first, with what each has downloaded and has left.
    /// The newest thousand; the export has everyone.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryVisitorsQuery(Guid GalleryId) : IRequest<ClientGalleryVisitorsModel>;

    public class GetClientGalleryVisitorsQueryHandler(ElysianContext context) : IRequestHandler<GetClientGalleryVisitorsQuery, ClientGalleryVisitorsModel>
    {
        public const int Most = 1000;

        public async Task<ClientGalleryVisitorsModel> Handle(GetClientGalleryVisitorsQuery request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            return new ClientGalleryVisitorsModel(await context.RegisteredVisitorsAsync(gallery, Most, cancellationToken));
        }
    }

    /// <summary>
    /// Every visitor who gave an email address, as a CSV file a spreadsheet opens. The host writes it out as
    /// it is.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryVisitorsExportQuery(Guid GalleryId) : IRequest<ClientGalleryFileModel>;

    public class GetClientGalleryVisitorsExportQueryHandler(ElysianContext context) : IRequestHandler<GetClientGalleryVisitorsExportQuery, ClientGalleryFileModel>
    {
        public const string ContentType = "text/csv; charset=utf-8";

        public static readonly string[] Columns = ["Email", "Name", "Contact", "Registered", "First seen", "Last seen", "Photos downloaded"];

        public async Task<ClientGalleryFileModel> Handle(GetClientGalleryVisitorsExportQuery request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var visitors = await context.RegisteredVisitorsAsync(gallery, null, cancellationToken);

            var csv = new StringBuilder();
            csv.Append(Line(Columns));
            foreach (var visitor in visitors)
            {
                csv.Append(Line([visitor.Email, visitor.Name, visitor.Contact ? "Yes" : "No", When(visitor.RegisteredAt), When(visitor.FirstSeenAt),
                    When(visitor.LastSeenAt), visitor.Downloaded.ToString(CultureInfo.InvariantCulture)]));
            }

            // With a byte-order mark, or a spreadsheet reads names in other alphabets as nonsense
            var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv.ToString())).ToArray();
            return new ClientGalleryFileModel($"{gallery.Slug}-visitors.csv", ContentType, bytes);
        }

        private static string When(DateTimeOffset? at) => at?.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? string.Empty;

        public static string Line(IEnumerable<string?> cells) => string.Join(',', cells.Select(Cell)) + "\r\n";

        /// <summary>
        /// One cell. A visitor typed their own name, and a spreadsheet runs a cell that starts like a formula,
        /// so such a cell gets a leading apostrophe and is shown as the text it is.
        /// </summary>
        public static string Cell(string? value)
        {
            var text = value ?? string.Empty;
            if (text.Length > 0 && text[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            {
                text = "'" + text;
            }
            return text.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? $"\"{text.Replace("\"", "\"\"")}\"" : text;
        }
    }

    /// <summary>
    /// The extra downloads given in a gallery, newest first
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryGrantsQuery(Guid GalleryId) : IRequest<ClientGalleryGrantsModel>;

    public class GetClientGalleryGrantsQueryHandler(ElysianContext context) : IRequestHandler<GetClientGalleryGrantsQuery, ClientGalleryGrantsModel>
    {
        public async Task<ClientGalleryGrantsModel> Handle(GetClientGalleryGrantsQuery request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var grants = await context.ClientGalleryDownloadGrants.AsNoTracking()
                .Where(g => g.GalleryId == gallery.GalleryId)
                .OrderByDescending(g => g.CreatedAt)
                .ToListAsync(cancellationToken);
            return new ClientGalleryGrantsModel([.. grants.Select(g => g.ToModel())]);
        }
    }

    /// <summary>
    /// Every download from a gallery, newest first, a page at a time
    /// </summary>
    /// <param name="Before">The "next" of the page before, or null for the newest</param>
    /// <param name="Take">1 to 200; 50 when not given</param>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryDownloadsQuery(Guid GalleryId, string? Before = null, int? Take = null) : IRequest<ClientGalleryDownloadsPageModel>;

    public class GetClientGalleryDownloadsQueryValidator : AbstractValidator<GetClientGalleryDownloadsQuery>
    {
        public GetClientGalleryDownloadsQueryValidator() => ClientGalleryPeople.Paging(RuleFor(v => v.Before), RuleFor(v => v.Take));
    }

    public class GetClientGalleryDownloadsQueryHandler(ElysianContext context) : IRequestHandler<GetClientGalleryDownloadsQuery, ClientGalleryDownloadsPageModel>
    {
        public async Task<ClientGalleryDownloadsPageModel> Handle(GetClientGalleryDownloadsQuery request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var take = ClientGalleryPeople.PageSize(request.Take);
            var before = ClientGalleryPeople.Cursor(request.Before);

            // One more than asked for says whether there is another page
            var rows = await context.ClientGalleryDownloads.AsNoTracking()
                .Where(d => d.GalleryId == gallery.GalleryId && (before == null || d.DownloadId < before))
                .OrderByDescending(d => d.DownloadId)
                .Take(take + 1)
                .ToListAsync(cancellationToken);
            var page = rows.Take(take).ToList();

            return new ClientGalleryDownloadsPageModel(
                [.. page.Select(d => new ClientGalleryDownloadItemModel(ClientGalleryPeople.Id(d.DownloadId), d.At, d.Email, d.Kind, d.Size, d.FileName, d.Photos, d.Bytes))],
                rows.Count > take ? ClientGalleryPeople.Id(page[^1].DownloadId) : null);
        }
    }

    /// <summary>
    /// What has happened in a gallery, newest first, a page at a time
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryActivityQuery(Guid GalleryId, string? Before = null, int? Take = null) : IRequest<ClientGalleryActivityPageModel>;

    public class GetClientGalleryActivityQueryValidator : AbstractValidator<GetClientGalleryActivityQuery>
    {
        public GetClientGalleryActivityQueryValidator() => ClientGalleryPeople.Paging(RuleFor(v => v.Before), RuleFor(v => v.Take));
    }

    public class GetClientGalleryActivityQueryHandler(ElysianContext context) : IRequestHandler<GetClientGalleryActivityQuery, ClientGalleryActivityPageModel>
    {
        public async Task<ClientGalleryActivityPageModel> Handle(GetClientGalleryActivityQuery request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var take = ClientGalleryPeople.PageSize(request.Take);
            var before = ClientGalleryPeople.Cursor(request.Before);

            var rows = await context.ClientGalleryActivities.AsNoTracking()
                .Where(a => a.GalleryId == gallery.GalleryId && (before == null || a.ActivityId < before))
                .OrderByDescending(a => a.ActivityId)
                .Take(take + 1)
                .ToListAsync(cancellationToken);
            var page = rows.Take(take).ToList();

            return new ClientGalleryActivityPageModel(
                [.. page.Select(a => new ClientGalleryActivityItemModel(ClientGalleryPeople.Id(a.ActivityId), a.At, a.Kind, a.Email, Detail(a.Detail)))],
                rows.Count > take ? ClientGalleryPeople.Id(page[^1].ActivityId) : null);
        }

        /// <summary>What was written with the event, as an object; anything that isn't one is left out</summary>
        public static JsonElement? Detail(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }
            try
            {
                using var document = JsonDocument.Parse(json);
                return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// A gallery's views, new visitors and photos downloaded for each of the last so many UTC days, today
    /// included, and their totals
    /// </summary>
    /// <param name="Days">1 to 365; 30 when not given</param>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryStatsQuery(Guid GalleryId, int? Days = null) : IRequest<ClientGalleryStatsModel>;

    public class GetClientGalleryStatsQueryValidator : AbstractValidator<GetClientGalleryStatsQuery>
    {
        public GetClientGalleryStatsQueryValidator() =>
            RuleFor(v => v.Days).Must(d => d is null or (>= 1 and <= 365)).WithMessage("Ask for between 1 and 365 days.");
    }

    public class GetClientGalleryStatsQueryHandler(ElysianContext context, TimeProvider timeProvider) : IRequestHandler<GetClientGalleryStatsQuery, ClientGalleryStatsModel>
    {
        public const int DefaultDays = 30;

        public async Task<ClientGalleryStatsModel> Handle(GetClientGalleryStatsQuery request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var days = Math.Clamp(request.Days ?? DefaultDays, 1, 365);

            var today = ClientGalleryVisitors.Day(timeProvider.GetUtcNow());
            var first = today.AddDays(1 - days);
            var from = new DateTimeOffset(first.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

            var stats = await context.ClientGalleryDailyStats.AsNoTracking()
                .Where(s => s.GalleryId == gallery.GalleryId && s.Day >= first)
                .ToDictionaryAsync(s => s.Day, cancellationToken);
            var downloads = (await context.ClientGalleryDownloads.AsNoTracking()
                    .Where(d => d.GalleryId == gallery.GalleryId && d.At >= from)
                    .Select(d => new { d.At, d.Photos })
                    .ToListAsync(cancellationToken))
                .GroupBy(d => ClientGalleryVisitors.Day(d.At))
                .ToDictionary(g => g.Key, g => g.Sum(d => d.Photos));
            var registered = await context.ClientGalleryVisitors.CountAsync(v => v.GalleryId == gallery.GalleryId && v.RegisteredAt != null && v.RegisteredAt >= from,
                cancellationToken);

            var each = Enumerable.Range(0, days)
                .Select(i => first.AddDays(i))
                .Select(day => new ClientGalleryStatsDayModel(day, stats.GetValueOrDefault(day)?.Views ?? 0, stats.GetValueOrDefault(day)?.Visitors ?? 0,
                    downloads.GetValueOrDefault(day)))
                .ToList();

            return new ClientGalleryStatsModel(each,
                new ClientGalleryStatsTotalsModel(each.Sum(d => d.Views), each.Sum(d => d.Visitors), each.Sum(d => d.Downloads), registered));
        }
    }
}
