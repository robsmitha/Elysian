using System.Globalization;
using System.Text;
using System.Text.Json;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.ClientGalleries.Queries
{
    /// <summary>
    /// The fixed English word for each kind of activity, as the CSV files say it. The admin app's own
    /// sentences stay the app's.
    /// </summary>
    public static class ClientGalleryActivityLabels
    {
        public static readonly IReadOnlyDictionary<string, string> All = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ClientGalleryActivityKinds.Registered] = "Registered",
            [ClientGalleryActivityKinds.Verified] = "Confirmed their email",
            [ClientGalleryActivityKinds.Downloaded] = "Downloaded",
            [ClientGalleryActivityKinds.ZipRequested] = "Asked for a ZIP",
            [ClientGalleryActivityKinds.WrongCode] = "Wrong access code",
            [ClientGalleryActivityKinds.WrongPin] = "Wrong PIN",
            [ClientGalleryActivityKinds.Invited] = "Invitation sent",
            [ClientGalleryActivityKinds.Reminded] = "Reminder sent",
            [ClientGalleryActivityKinds.Gift] = "Downloads given",
            [ClientGalleryActivityKinds.Favorited] = "Started a list",
            [ClientGalleryActivityKinds.Submitted] = "Sent a list",
            [ClientGalleryActivityKinds.Commented] = "Commented",
        };

        /// <summary>The label, or the kind itself for one written by a later version</summary>
        public static string For(string kind) => All.GetValueOrDefault(kind) ?? kind;

        /// <summary>The detail written with an event as "key: value" pairs joined by "; ", or empty</summary>
        public static string Details(string? json)
        {
            if (GetClientGalleryActivityQueryHandler.Detail(json) is not { } detail)
            {
                return string.Empty;
            }
            return string.Join("; ", detail.EnumerateObject().Select(p => $"{p.Name}: {p.Value.ValueKind switch
            {
                JsonValueKind.String => p.Value.GetString(),
                JsonValueKind.Null => string.Empty,
                _ => p.Value.GetRawText(),
            }}"));
        }
    }

    /// <summary>
    /// The CSV files: UTF-8 with a byte-order mark, so a spreadsheet reads names in other alphabets, and every
    /// cell through the guard against formulas (<see cref="GetClientGalleryVisitorsExportQueryHandler.Cell"/>)
    /// </summary>
    public static class ClientGalleryCsv
    {
        public static ClientGalleryFileModel File(string fileName, IEnumerable<string> columns, IEnumerable<IEnumerable<string?>> rows)
        {
            var csv = new StringBuilder();
            csv.Append(GetClientGalleryVisitorsExportQueryHandler.Line(columns));
            foreach (var row in rows)
            {
                csv.Append(GetClientGalleryVisitorsExportQueryHandler.Line(row));
            }
            var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv.ToString())).ToArray();
            return new ClientGalleryFileModel(fileName, GetClientGalleryVisitorsExportQueryHandler.ContentType, bytes);
        }

        public static string When(DateTimeOffset? at) => at?.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? string.Empty;

        public static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

        public static int Rows(ClientGallerySettings settings) => Math.Max(1, settings.CsvMaxRows);

        /// <summary>The site's galleries that are not deleted, so a deleted gallery's records waiting for their job show nowhere</summary>
        public static IQueryable<T> OfLiveGalleries<T>(this IQueryable<T> rows, ElysianContext context, System.Linq.Expressions.Expression<Func<T, Guid>> gallery)
        {
            var live = context.ClientGalleries.Select(g => g.GalleryId);
            var parameter = gallery.Parameters[0];
            var contains = System.Linq.Expressions.Expression.Call(typeof(Queryable), nameof(Queryable.Contains), [typeof(Guid)], live.Expression, gallery.Body);
            return rows.Where(System.Linq.Expressions.Expression.Lambda<Func<T, bool>>(contains, parameter));
        }
    }

    // ---- Across the site

    /// <summary>
    /// What has happened in every gallery of the site, newest first, a page at a time, each item naming its
    /// gallery. Optionally of some kinds only.
    /// </summary>
    /// <param name="Kinds">Kinds separated by commas (<see cref="ClientGalleryActivityKinds"/>), or empty for all</param>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleriesActivityQuery(string? Kinds = null, string? Before = null, int? Take = null) : IRequest<ClientGallerySiteActivityPageModel>;

    public class GetClientGalleriesActivityQueryValidator : AbstractValidator<GetClientGalleriesActivityQuery>
    {
        public const string UnknownKind = "Choose kinds of activity from the list.";

        public GetClientGalleriesActivityQueryValidator()
        {
            ClientGalleryPeople.Paging(RuleFor(v => v.Before), RuleFor(v => v.Take));
            RuleFor(v => v.Kinds).Must(kinds => GetClientGalleriesActivityQueryHandler.Parse(kinds) != null).WithMessage(UnknownKind);
        }
    }

    public class GetClientGalleriesActivityQueryHandler(ElysianContext context) : IRequestHandler<GetClientGalleriesActivityQuery, ClientGallerySiteActivityPageModel>
    {
        /// <summary>The kinds asked for, empty for all, or null when one is not a kind</summary>
        public static List<string>? Parse(string? kinds)
        {
            var list = (kinds ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();
            return list.All(ClientGalleryActivityLabels.All.ContainsKey) ? list : null;
        }

        public async Task<ClientGallerySiteActivityPageModel> Handle(GetClientGalleriesActivityQuery request, CancellationToken cancellationToken)
        {
            var kinds = Parse(request.Kinds) ?? [];
            var take = ClientGalleryPeople.PageSize(request.Take);
            var before = ClientGalleryPeople.Cursor(request.Before);

            var rows = await context.ClientGalleryActivities.AsNoTracking()
                .OfLiveGalleries(context, a => a.GalleryId)
                .Where(a => (before == null || a.ActivityId < before) && (kinds.Count == 0 || kinds.Contains(a.Kind)))
                .OrderByDescending(a => a.ActivityId)
                .Take(take + 1)
                .ToListAsync(cancellationToken);
            var page = rows.Take(take).ToList();
            var ids = page.Select(a => a.GalleryId).Distinct().ToList();
            var titles = await context.ClientGalleries.AsNoTracking().Where(g => ids.Contains(g.GalleryId)).ToDictionaryAsync(g => g.GalleryId, g => g.Title, cancellationToken);

            return new ClientGallerySiteActivityPageModel(
                [.. page.Select(a => new ClientGallerySiteActivityItemModel(ClientGalleryPeople.Id(a.ActivityId), a.At, a.Kind, a.Email,
                    GetClientGalleryActivityQueryHandler.Detail(a.Detail), a.GalleryId, titles.GetValueOrDefault(a.GalleryId) ?? string.Empty))],
                rows.Count > take ? ClientGalleryPeople.Id(page[^1].ActivityId) : null);
        }
    }

    /// <summary>The gallery figures for each of the last so many UTC days, summed over every gallery of the site</summary>
    /// <param name="Days">1 to 365; 30 when not given</param>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleriesStatsQuery(int? Days = null) : IRequest<ClientGalleryStatsModel>;

    public class GetClientGalleriesStatsQueryValidator : AbstractValidator<GetClientGalleriesStatsQuery>
    {
        public GetClientGalleriesStatsQueryValidator() =>
            RuleFor(v => v.Days).Must(d => d is null or (>= 1 and <= 365)).WithMessage("Ask for between 1 and 365 days.");
    }

    public class GetClientGalleriesStatsQueryHandler(ElysianContext context, TimeProvider timeProvider) : IRequestHandler<GetClientGalleriesStatsQuery, ClientGalleryStatsModel>
    {
        public Task<ClientGalleryStatsModel> Handle(GetClientGalleriesStatsQuery request, CancellationToken cancellationToken) =>
            ClientGalleryFigures.ForAsync(context, timeProvider, null, request.Days, cancellationToken);
    }

    /// <summary>The daily figures of one gallery, or of all of them</summary>
    public static class ClientGalleryFigures
    {
        /// <summary>The UTC days the figures cover, ending today: how many, the first, and the moment it starts</summary>
        private static (int Count, DateOnly First, DateTimeOffset From) Window(TimeProvider timeProvider, int? days)
        {
            var count = Math.Clamp(days ?? GetClientGalleryStatsQueryHandler.DefaultDays, 1, 365);
            var first = ClientGalleryVisitors.Day(timeProvider.GetUtcNow()).AddDays(1 - count);
            return (count, first, new DateTimeOffset(first.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));
        }

        /// <summary>
        /// The views of every live gallery of the site over the same days as <see cref="ForAsync"/>, in one
        /// read: the number the activity page shows as its total, for a page that needs nothing else
        /// </summary>
        public static async Task<int> ViewsAsync(ElysianContext context, TimeProvider timeProvider, int? days, CancellationToken cancellationToken)
        {
            var (_, first, _) = Window(timeProvider, days);
            return await context.ClientGalleryDailyStats.AsNoTracking()
                .OfLiveGalleries(context, s => s.GalleryId)
                .Where(s => s.Day >= first)
                .SumAsync(s => (int?)s.Views, cancellationToken) ?? 0;
        }

        public static async Task<ClientGalleryStatsModel> ForAsync(ElysianContext context, TimeProvider timeProvider, Guid? galleryId, int? days,
            CancellationToken cancellationToken)
        {
            var (count, first, from) = Window(timeProvider, days);

            var stats = (await context.ClientGalleryDailyStats.AsNoTracking()
                    .OfLiveGalleries(context, s => s.GalleryId)
                    .Where(s => (galleryId == null || s.GalleryId == galleryId) && s.Day >= first)
                    .Select(s => new { s.Day, s.Views, s.Visitors })
                    .ToListAsync(cancellationToken))
                .GroupBy(s => s.Day)
                .ToDictionary(g => g.Key, g => (Views: g.Sum(s => s.Views), Visitors: g.Sum(s => s.Visitors)));
            var downloads = (await context.ClientGalleryDownloads.AsNoTracking()
                    .OfLiveGalleries(context, d => d.GalleryId)
                    .Where(d => (galleryId == null || d.GalleryId == galleryId) && d.At >= from)
                    .Select(d => new { d.At, d.Photos })
                    .ToListAsync(cancellationToken))
                .GroupBy(d => ClientGalleryVisitors.Day(d.At))
                .ToDictionary(g => g.Key, g => g.Sum(d => d.Photos));
            var registered = await context.ClientGalleryVisitors
                .OfLiveGalleries(context, v => v.GalleryId)
                .CountAsync(v => (galleryId == null || v.GalleryId == galleryId) && v.RegisteredAt != null && v.RegisteredAt >= from, cancellationToken);

            var each = Enumerable.Range(0, count)
                .Select(i => first.AddDays(i))
                .Select(day => new ClientGalleryStatsDayModel(day, stats.GetValueOrDefault(day).Views, stats.GetValueOrDefault(day).Visitors,
                    downloads.GetValueOrDefault(day)))
                .ToList();
            return new ClientGalleryStatsModel(each,
                new ClientGalleryStatsTotalsModel(each.Sum(d => d.Views), each.Sum(d => d.Visitors), each.Sum(d => d.Downloads), registered));
        }
    }

    // ---- CSV files of one gallery

    /// <summary>A gallery's activity as a CSV file, newest first, at most CsvMaxRows rows</summary>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryActivityExportQuery(Guid GalleryId) : IRequest<ClientGalleryFileModel>;

    public class GetClientGalleryActivityExportQueryHandler(ElysianContext context, IOptions<ClientGallerySettings> settings)
        : IRequestHandler<GetClientGalleryActivityExportQuery, ClientGalleryFileModel>
    {
        public static readonly string[] Columns = ["When (UTC)", "What", "Email", "Details"];

        public async Task<ClientGalleryFileModel> Handle(GetClientGalleryActivityExportQuery request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var rows = await context.ClientGalleryActivities.AsNoTracking()
                .Where(a => a.GalleryId == gallery.GalleryId)
                .OrderByDescending(a => a.ActivityId)
                .Take(ClientGalleryCsv.Rows(settings.Value))
                .ToListAsync(cancellationToken);
            return ClientGalleryCsv.File($"{gallery.Slug}-activity.csv", Columns,
                rows.Select(a => new[] { ClientGalleryCsv.When(a.At), ClientGalleryActivityLabels.For(a.Kind), a.Email, ClientGalleryActivityLabels.Details(a.Detail) }));
        }
    }

    /// <summary>A gallery's downloads as a CSV file, newest first, at most CsvMaxRows rows</summary>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryDownloadsExportQuery(Guid GalleryId) : IRequest<ClientGalleryFileModel>;

    public class GetClientGalleryDownloadsExportQueryHandler(ElysianContext context, IOptions<ClientGallerySettings> settings)
        : IRequestHandler<GetClientGalleryDownloadsExportQuery, ClientGalleryFileModel>
    {
        public static readonly string[] Columns = ["When (UTC)", "Email", "What", "Size", "File", "Photos", "Bytes"];

        public async Task<ClientGalleryFileModel> Handle(GetClientGalleryDownloadsExportQuery request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var rows = await context.ClientGalleryDownloads.AsNoTracking()
                .Where(d => d.GalleryId == gallery.GalleryId)
                .OrderByDescending(d => d.DownloadId)
                .Take(ClientGalleryCsv.Rows(settings.Value))
                .ToListAsync(cancellationToken);
            return ClientGalleryCsv.File($"{gallery.Slug}-downloads.csv", Columns,
                rows.Select(d => new[] { ClientGalleryCsv.When(d.At), d.Email, d.Kind, d.Size, d.FileName, ClientGalleryCsv.Number(d.Photos), ClientGalleryCsv.Number(d.Bytes) }));
        }
    }

    /// <summary>
    /// Every list of favorites in a gallery as one CSV file, one row per photo: the newest list first, each
    /// list's photos in the gallery's order. At most CsvMaxRows rows.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryListsExportQuery(Guid GalleryId) : IRequest<ClientGalleryFileModel>;

    public class GetClientGalleryListsExportQueryHandler(ElysianContext context, IOptions<ClientGallerySettings> settings)
        : IRequestHandler<GetClientGalleryListsExportQuery, ClientGalleryFileModel>
    {
        public static readonly string[] Columns = ["Email", "Name", "List", "Sent", "File name", "Set", "Note", "Added"];

        public async Task<ClientGalleryFileModel> Handle(GetClientGalleryListsExportQuery request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var lists = await context.ClientGalleryFavoriteLists.AsNoTracking()
                .Where(l => l.GalleryId == gallery.GalleryId)
                .OrderByDescending(l => l.CreatedAt)
                .ToListAsync(cancellationToken);
            var models = await context.ToListModelsAsync(gallery, lists, cancellationToken);

            var most = ClientGalleryCsv.Rows(settings.Value);
            var rows = new List<string?[]>();
            foreach (var list in models)
            {
                if (rows.Count >= most)
                {
                    break;
                }
                foreach (var photo in await context.ToListPhotosAsync(gallery.GalleryId, list.Id, cancellationToken))
                {
                    rows.Add([list.Visitor.Email, list.Visitor.Name, list.Name, ClientGalleryCsv.When(list.SubmittedAt), photo.FileName, photo.SetName, photo.Note,
                        ClientGalleryCsv.When(photo.AddedAt)]);
                }
            }
            return ClientGalleryCsv.File($"{gallery.Slug}-favorites.csv", Columns, rows.Take(most));
        }
    }

    /// <summary>A gallery's daily figures as a CSV file, the newest day first</summary>
    /// <param name="Days">1 to 365; 30 when not given</param>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryStatsExportQuery(Guid GalleryId, int? Days = null) : IRequest<ClientGalleryFileModel>;

    public class GetClientGalleryStatsExportQueryValidator : AbstractValidator<GetClientGalleryStatsExportQuery>
    {
        public GetClientGalleryStatsExportQueryValidator() =>
            RuleFor(v => v.Days).Must(d => d is null or (>= 1 and <= 365)).WithMessage("Ask for between 1 and 365 days.");
    }

    public class GetClientGalleryStatsExportQueryHandler(ElysianContext context, TimeProvider timeProvider)
        : IRequestHandler<GetClientGalleryStatsExportQuery, ClientGalleryFileModel>
    {
        public static readonly string[] Columns = ["Day", "Views", "Visitors", "Photos downloaded"];

        public async Task<ClientGalleryFileModel> Handle(GetClientGalleryStatsExportQuery request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var figures = await ClientGalleryFigures.ForAsync(context, timeProvider, gallery.GalleryId, request.Days, cancellationToken);
            return ClientGalleryCsv.File($"{gallery.Slug}-figures.csv", Columns, figures.Days.Reverse().Select(d => new[]
            {
                d.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ClientGalleryCsv.Number(d.Views), ClientGalleryCsv.Number(d.Visitors),
                ClientGalleryCsv.Number(d.Downloads),
            }));
        }
    }

    // ---- CSV files of the site

    /// <summary>Every gallery's activity as one CSV file, newest first, at most CsvMaxRows rows</summary>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleriesActivityExportQuery : IRequest<ClientGalleryFileModel>;

    public class GetClientGalleriesActivityExportQueryHandler(ElysianContext context, IOptions<ClientGallerySettings> settings)
        : IRequestHandler<GetClientGalleriesActivityExportQuery, ClientGalleryFileModel>
    {
        public const string FileName = "client-galleries-activity.csv";
        public static readonly string[] Columns = ["Gallery", "When (UTC)", "What", "Email", "Details"];

        public async Task<ClientGalleryFileModel> Handle(GetClientGalleriesActivityExportQuery request, CancellationToken cancellationToken)
        {
            var rows = await context.ClientGalleryActivities.AsNoTracking()
                .OfLiveGalleries(context, a => a.GalleryId)
                .OrderByDescending(a => a.ActivityId)
                .Take(ClientGalleryCsv.Rows(settings.Value))
                .ToListAsync(cancellationToken);
            var titles = await context.ClientGalleries.AsNoTracking().ToDictionaryAsync(g => g.GalleryId, g => g.Title, cancellationToken);
            return ClientGalleryCsv.File(FileName, Columns, rows.Select(a => new[]
            {
                titles.GetValueOrDefault(a.GalleryId), ClientGalleryCsv.When(a.At), ClientGalleryActivityLabels.For(a.Kind), a.Email,
                ClientGalleryActivityLabels.Details(a.Detail),
            }));
        }
    }

    /// <summary>The site's galleries as a CSV file, the newest made first, at most CsvMaxRows rows</summary>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleriesExportQuery : IRequest<ClientGalleryFileModel>;

    public class GetClientGalleriesExportQueryHandler(ElysianContext context, IOptions<ClientGallerySettings> settings)
        : IRequestHandler<GetClientGalleriesExportQuery, ClientGalleryFileModel>
    {
        public const string FileName = "client-galleries.csv";
        public static readonly string[] Columns = ["Title", "Link", "Status", "Event date", "Expires", "Folder", "Starred", "Photos", "Size (MB)", "Made"];

        public async Task<ClientGalleryFileModel> Handle(GetClientGalleriesExportQuery request, CancellationToken cancellationToken)
        {
            var galleries = await context.ClientGalleries.AsNoTracking()
                .OrderByDescending(g => g.CreatedAt)
                .Take(ClientGalleryCsv.Rows(settings.Value))
                .ToListAsync(cancellationToken);
            var photos = await context.ClientGalleryMedia
                .Where(m => m.ReplacesMediaId == null)
                .GroupBy(m => m.GalleryId)
                .Select(g => new { GalleryId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.GalleryId, g => g.Count, cancellationToken);
            var folders = await context.ClientGalleryFolders.AsNoTracking().ToDictionaryAsync(f => f.FolderId, f => f.Name, cancellationToken);
            var host = await context.SiteHostAsync(cancellationToken);

            return ClientGalleryCsv.File(FileName, Columns, galleries.Select(g => new[]
            {
                g.Title,
                host == null ? null : $"{TenantHosts.Url(host)}/g/{g.Slug}",
                ClientGalleryHeads.StatusName(g.Status),
                g.EventDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ClientGalleryCsv.When(g.ExpiresAt),
                g.FolderId is Guid folderId ? folders.GetValueOrDefault(folderId) : null,
                g.IsStarred ? "Yes" : "No",
                ClientGalleryCsv.Number(photos.GetValueOrDefault(g.GalleryId)),
                (g.StoredBytes / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture),
                ClientGalleryCsv.When(g.CreatedAt),
            }));
        }
    }
}
