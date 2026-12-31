using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Photos;
using Elysian.Application.Features.Photos.Commands;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Shop
{
    // ---- What the page is shown

    /// <param name="Field">What it is matched to, or null for a column that isn't used</param>
    /// <param name="Fixed">Only this layout knows what it means: it can't be matched to something else</param>
    /// <param name="Samples">The first few things in it</param>
    public sealed record ShopImportColumnModel(int Column, string Heading, string? Field, Guid? LocationId, bool Sure, bool Fixed, IReadOnlyList<string> Samples);

    public sealed record ShopImportItemModel(int Index, IReadOnlyList<int> Rows, string Name, string? Category, long FromCents, bool Varies, int Combinations, IReadOnlyList<string> Choices,
        int Photos, int? Count, string Fate, Guid? SameId, string? SameName, IReadOnlyList<ShopImportProblem> Problems);

    /// <summary>The file as it would come in: how many items, and what would become of them</summary>
    /// <param name="Fixes">How many problems have something suggested to put right</param>
    public sealed record ShopImportCheck(int Items, int Ready, int Look, int Stopped, int Adding, int Updating, int Skipping, int Fixes, IReadOnlyList<string> NewCategories, int Room,
        IReadOnlyList<ShopImportItemModel> Shown, int ShownTotal, int Page);

    /// <summary>An import, from the file being read to its end</summary>
    /// <param name="Check">While it waits to be looked over; null once it is started</param>
    /// <param name="NeedsLocation">There are counts, and it hasn't been said whose they are</param>
    /// <param name="UndoUntil">Until when what it added can be taken out again; null when it can't</param>
    /// <param name="OnSite">False when what it brought is saved and the live site doesn't show it yet</param>
    public sealed record ShopImportModel(Guid Id, string Source, string? SourceTitle, string? FileName, string Status, string MatchedBy, IReadOnlyList<ShopImportColumnModel> Columns,
        IReadOnlyList<ShopImportField> Fields, ShopImportOptions Options, IReadOnlyList<ShopLocationName> Locations, bool NeedsName, bool NeedsLocation, ShopImportCheck? Check,
        int Items, int Added, int Updated, int Skipped, int Failed, int PhotosWaiting, int PhotosAdded, IReadOnlyList<ShopImportPhotoFailed> PhotosFailed,
        IReadOnlyList<ShopImportRowFailed> FailedRows, DateTimeOffset CreatedAt, DateTimeOffset? FinishedAt, DateTimeOffset? UndoUntil, bool OnSite, string? By)
    {
        /// <summary>After undoing: the items that were kept, and why</summary>
        public IReadOnlyList<ShopBulkSkipped> Kept { get; init; } = [];
    }

    public sealed record ShopImportRowFailed(int Row, string Name, string Reason);

    public sealed record ShopImportPhotoFailed(Guid ItemId, string Item, string Url, string Reason);

    /// <summary>One import in the list of the last ones</summary>
    public sealed record ShopImportSummary(Guid Id, string? SourceTitle, string? FileName, string Status, int Items, int Added, int Updated, int Skipped, int Failed, DateTimeOffset CreatedAt,
        DateTimeOffset? UndoUntil, string? By);

    public sealed record ShopImportsModel(IReadOnlyList<ShopImportSummary> Imports, int Room, int MaxItems);

    /// <summary>What the import's requests and its job share: reading its rows as items, and showing it</summary>
    public class ShopImportReader(ElysianContext context, ShopCatalogReader catalog, ShopImportSources sources, TimeProvider? timeProvider = null)
    {
        public const int PageSize = 50;
        public const int MostShown = 100;
        public const string NotFound = "That import isn't here any more.";

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        public DateTimeOffset Now => (timeProvider ?? TimeProvider.System).GetUtcNow();

        public DateOnly Today => DateOnly.FromDateTime(Now.UtcDateTime);

        public async Task<ShopImport> ImportAsync(Guid id, CancellationToken cancellationToken) =>
            await context.ShopImports.FirstOrDefaultAsync(i => i.ShopImportId == id, cancellationToken) ?? throw new NotFoundException(NotFound);

        public static IReadOnlyList<string> Cells(string json) => JsonSerializer.Deserialize<List<string>>(json, Json) ?? [];

        public static string CellsJson(IReadOnlyList<string> cells) => JsonSerializer.Serialize(cells, Json);

        public static Dictionary<int, string>? Fixes(string? json) => json == null ? null : JsonSerializer.Deserialize<Dictionary<int, string>>(json, Json);

        public static string? FixesJson(Dictionary<int, string> fixes) => fixes.Count == 0 ? null : JsonSerializer.Serialize(fixes, Json);

        public async Task<ShopImportShop> ShopAsync(ShopImport import, CancellationToken cancellationToken)
        {
            var items = await context.ShopItems.AsNoTracking().Include(i => i.Variants).AsSplitQuery().ToListAsync(cancellationToken);
            return new(items, await context.ShopCategories.AsNoTracking().ToListAsync(cancellationToken), await context.ShopLocationNamesAsync(cancellationToken))
            {
                // Not those this import has added itself: two things of one name in it are two items
                ByName = sources.Find(import.Source)?.MatchesNames == true
                    ? items.Where(i => i.Kind == ShopItemKinds.Good && i.CreatedAt < import.CreatedAt).ToLookup(i => i.Name.ToLowerInvariant()) : null,
            };
        }

        /// <summary>Rows as items, before they are compared with the shop</summary>
        public IReadOnlyList<ShopImportDraft> Drafts(ShopImport import, IReadOnlyList<ShopImportRow> rows, IReadOnlyList<ShopLocationName> locations)
        {
            var (mapping, headings, options) = (ShopImportMapping.Read(import.MappingJson), Cells(import.HeadingsJson), ShopImportOptions.Read(import.OptionsJson));
            var values = rows.Select(r => ShopImportValues.Read(r.Number, Cells(r.CellsJson), Fixes(r.FixesJson), mapping, headings)).ToList();
            sources.Find(mapping.Source)?.Arrange(values);
            var location = options.LocationId ?? (locations.Count == 1 ? locations[0].Id : null);
            var drafts = ShopImportItems.Group(values).Select(g => ShopImportItems.Build(g, location)).ToList();
            for (var i = 0; i < drafts.Count; i++)
            {
                drafts[i].Index = i;
            }
            return drafts;
        }

        /// <summary>Every item of an import that waits to be looked over, compared with the shop as it is now</summary>
        public async Task<(IReadOnlyList<ShopImportDraft> Drafts, ShopImportShop Shop)> CheckAsync(ShopImport import, IReadOnlyList<ShopImportRow> rows, CancellationToken cancellationToken)
        {
            var shop = await ShopAsync(import, cancellationToken);
            var drafts = Drafts(import, rows, shop.Locations);
            var mapping = ShopImportMapping.Read(import.MappingJson);
            shop.Compare(drafts, ShopImportOptions.Read(import.OptionsJson), (_, field, _) => mapping.Columns.FirstOrDefault(c => c.Field == field)?.Column);
            // An idea of the assistant's stands only while the cell and what its column is are what it was asked about
            var ideas = ShopImportSuggestion.Read(import.SuggestionsJson).ToDictionary(i => (i.Row, i.Column));
            foreach (var draft in ideas.Count == 0 ? [] : drafts)
            {
                for (var i = 0; i < draft.Problems.Count; i++)
                {
                    if (draft.Problems[i] is { Fix: null or "", Column: { } column } problem && ideas.TryGetValue((problem.Row, column), out var idea) && idea.Found == problem.Found
                        && mapping.Columns.Any(c => c.Column == column && c.Field == idea.Field))
                    {
                        draft.Problems[i] = problem with { Fix = idea.Value, Guessed = true };
                    }
                }
            }
            return (drafts, shop);
        }

        public Task<List<ShopImportRow>> RowsAsync(Guid id, CancellationToken cancellationToken) =>
            context.ShopImportRows.AsNoTracking().Where(r => r.ShopImportId == id).OrderBy(r => r.Number).ToListAsync(cancellationToken);

        public DateTimeOffset? UndoUntil(ShopImport import) =>
            import.Status == ShopImportStatuses.Done && import.Added > 0 && import.FinishedAt is { } at && at.AddDays(ShopImport.UndoDays) > Now ? at.AddDays(ShopImport.UndoDays) : null;

        /// <param name="show">Which items: "all", "look" for those with something to look at, or "stopped" for those that can't come in</param>
        public async Task<ShopImportModel> ModelAsync(ShopImport import, string? show, int page, CancellationToken cancellationToken)
        {
            var (mapping, headings, options) = (ShopImportMapping.Read(import.MappingJson), Cells(import.HeadingsJson), ShopImportOptions.Read(import.OptionsJson));
            var locations = await context.ShopLocationNamesAsync(cancellationToken);
            IReadOnlyList<ShopImportRow> rows = [];
            ShopImportCheck? check = null;
            if (import.Status == ShopImportStatuses.Checking)
            {
                rows = await RowsAsync(import.ShopImportId, cancellationToken);
                var (drafts, shop) = await CheckAsync(import, rows, cancellationToken);
                check = Check(drafts, shop, show, Math.Max(1, page));
            }

            var samples = rows.Take(200).Select(r => (Cells: Cells(r.CellsJson), Fixes: Fixes(r.FixesJson))).ToList();
            var columns = headings.Select((heading, i) =>
            {
                var match = mapping.Columns.FirstOrDefault(c => c.Column == i);
                return new ShopImportColumnModel(i, heading, match?.Field, match?.LocationId, match?.Sure ?? true, match != null && !ShopImportFields.Find(match.Field)!.Offered,
                    [.. samples.Select(s => i < s.Cells.Count ? s.Cells[i] : string.Empty).Where(c => c.Length > 0).Distinct().Take(3).Select(c => c.Length > 80 ? c[..80] + "…" : c)]);
            }).ToList();

            var photos = await context.ShopImportPhotos.AsNoTracking().Where(p => p.ShopImportId == import.ShopImportId).GroupBy(p => p.State).Select(g => new { State = g.Key, Count = g.Count() }).ToListAsync(cancellationToken);
            int Photos(string state) => photos.FirstOrDefault(p => p.State == state)?.Count ?? 0;
            return new(import.ShopImportId, import.Source, sources.Find(import.Source)?.Title, import.FileName, import.Status, mapping.By, columns, [.. ShopImportFields.All.Where(f => f.Offered)], options,
                locations, mapping.Columns.All(c => c.Field != ShopImportFields.Name), NeedsLocation(mapping, options, locations), check,
                import.Items, import.Added, import.Updated, import.Skipped, import.Failed, Photos(ShopImportPhotoStates.Waiting), Photos(ShopImportPhotoStates.Added),
                Photos(ShopImportPhotoStates.Failed) == 0 ? [] : await PhotosFailedAsync(import.ShopImportId, cancellationToken),
                import.Failed == 0 || import.Status == ShopImportStatuses.Checking ? [] : await FailedAsync(import, mapping, headings, cancellationToken),
                import.CreatedAt, import.FinishedAt, UndoUntil(import), await catalog.IsCurrentAsync(cancellationToken), import.By);
        }

        public static bool NeedsLocation(ShopImportMapping mapping, ShopImportOptions options, IReadOnlyList<ShopLocationName> locations) =>
            locations.Count != 1 && locations.All(l => l.Id != options.LocationId) && mapping.Columns.Any(c => c.Field == ShopImportFields.Count && c.LocationId == null);

        private static ShopImportCheck Check(IReadOnlyList<ShopImportDraft> drafts, ShopImportShop shop, string? show, int page)
        {
            var known = shop.Categories.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var wanted = drafts.Where(d => show switch { "look" => d.Problems.Count > 0, "stopped" => d.Stopped, _ => true }).ToList();
            return new(drafts.Count, drafts.Count(d => d.Problems.Count == 0 && d.Fate != ShopImportFates.Skip), drafts.Count(d => d.Problems.Count > 0 && !d.Stopped), drafts.Count(d => d.Stopped),
                drafts.Count(d => d.Fate == ShopImportFates.Add), drafts.Count(d => d.Fate == ShopImportFates.Update), drafts.Count(d => d.Fate == ShopImportFates.Skip),
                drafts.Sum(d => d.Problems.Count(p => p.Fix != null && p.Column != null)),
                [.. drafts.Where(d => d.Fate is ShopImportFates.Add or ShopImportFates.Update && d.Category != null).Select(d => d.Category!).Distinct(StringComparer.OrdinalIgnoreCase).Where(c => !known.Contains(c))
                    .Take(Math.Max(0, ShopCategory.MaxPerSite - known.Count))],
                shop.Room, [.. wanted.Skip((page - 1) * PageSize).Take(PageSize).Select(d => Shown(d, shop))], wanted.Count, page);
        }

        private static ShopImportItemModel Shown(ShopImportDraft d, ShopImportShop shop)
        {
            var prices = d.Variants.Select(v => v.PriceCents ?? d.PriceCents).DefaultIfEmpty(0).ToList();
            var counts = d.Variants.SelectMany(v => v.Counts).ToList();
            return new(d.Index, d.Rows, d.Name, d.Category, prices.Min(), prices.Max() > prices.Min(), Math.Max(1, d.Variants.Count), d.Choices, d.Photos.Count,
                counts.Count == 0 ? null : counts.Sum(c => c.Quantity), d.Fate, d.Same, d.Same is { } id ? shop.Find(id)?.Name : null, [.. d.Problems.Take(10)]);
        }

        private async Task<IReadOnlyList<ShopImportPhotoFailed>> PhotosFailedAsync(Guid id, CancellationToken cancellationToken)
        {
            var failed = await context.ShopImportPhotos.AsNoTracking().Where(p => p.ShopImportId == id && p.State == ShopImportPhotoStates.Failed).OrderBy(p => p.ShopItemId).ThenBy(p => p.SortOrder)
                .Take(MostShown).ToListAsync(cancellationToken);
            var ids = failed.Select(p => p.ShopItemId).Distinct().ToList();
            var names = await context.ShopItems.AsNoTracking().Where(i => ids.Contains(i.ShopItemId)).ToDictionaryAsync(i => i.ShopItemId, i => i.Name, cancellationToken);
            return [.. failed.Where(p => names.ContainsKey(p.ShopItemId)).Select(p => new ShopImportPhotoFailed(p.ShopItemId, names[p.ShopItemId], p.Url, p.Reason ?? string.Empty))];
        }

        private async Task<IReadOnlyList<ShopImportRowFailed>> FailedAsync(ShopImport import, ShopImportMapping mapping, IReadOnlyList<string> headings, CancellationToken cancellationToken)
        {
            var rows = await context.ShopImportRows.AsNoTracking().Where(r => r.ShopImportId == import.ShopImportId && r.State == ShopImportRowStates.Failed && r.Reason != null)
                .OrderBy(r => r.Number).Take(MostShown).ToListAsync(cancellationToken);
            return [.. rows.Select(r => new ShopImportRowFailed(r.Number,
                SiteTestimonials.CleanLine(ShopImportValues.Read(r.Number, Cells(r.CellsJson), Fixes(r.FixesJson), mapping, headings).Text(ShopImportFields.Name)) ?? string.Empty, r.Reason!))];
        }
    }

    // ---- A file is read

    /// <summary>
    /// Reads a file and matches its columns, and adds nothing to the shop: it waits to be looked over. One that was
    /// waiting before is dropped. The file itself is not kept, only its rows.
    /// </summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record ReadShopImportCommand(string? FileName, byte[]? Content) : IRequest<ShopImportModel>;

    public class ReadShopImportCommandHandler(ElysianContext context, ShopImportReader reader, ShopImportSources sources, ShopImportAssistance assistance, IClaimsPrincipalAccessor? user = null)
        : IRequestHandler<ReadShopImportCommand, ShopImportModel>
    {
        public async Task<ShopImportModel> Handle(ReadShopImportCommand request, CancellationToken cancellationToken)
        {
            ShopImportSheet sheet;
            try
            {
                sheet = ShopImportFiles.Read(request.Content ?? [], ShopImportNames.Known);
            }
            catch (ShopImportFileException ex)
            {
                throw new CustomValidationException([new ValidationFailure(nameof(request.Content), ex.Message)]);
            }
            return await ReadAsync(context, reader, await MappingAsync(sheet, cancellationToken), sheet, Path.GetFileName(request.FileName?.Replace('\\', '/')), user?.UserName, cancellationToken);
        }

        /// <summary>This shop's own last answer for the same headings, then a layout that is known, then the assistant, and the names of the columns when it has no answer</summary>
        private async Task<ShopImportMapping> MappingAsync(ShopImportSheet sheet, CancellationToken cancellationToken)
        {
            var locations = await context.ShopLocationNamesAsync(cancellationToken);
            var key = ShopImportFields.HeadingsKey(sheet.Headings);
            var before = await context.ShopImports.AsNoTracking().Where(i => i.HeadingsKey == key && i.MappingUsed).OrderByDescending(i => i.CreatedAt).Select(i => i.MappingJson).FirstOrDefaultAsync(cancellationToken);
            if (before != null)
            {
                var kept = ShopImportMapping.Read(before);
                return kept with { By = ShopImportMatchedBy.Before, Columns = [.. kept.Columns.Select(c => c with { Sure = true, LocationId = locations.Any(l => l.Id == c.LocationId) ? c.LocationId : null })] };
            }
            if (sources.Recognise(sheet.Headings, locations) is { } known)
            {
                return new(known.Source.Key, ShopImportMatchedBy.Layout, known.Columns);
            }
            var named = ShopImportNames.Match(sheet.Headings, sheet.Rows, locations);
            return await assistance.MatchAsync(sheet, named, locations, cancellationToken) is { } matched
                ? new(ShopImportSources.File, ShopImportMatchedBy.Assistant, matched)
                : new(ShopImportSources.File, ShopImportMatchedBy.Names, named);
        }

        /// <summary>Keeps what was read, from a file or from a connected account, for its owner to look over</summary>
        public static async Task<ShopImportModel> ReadAsync(ElysianContext context, ShopImportReader reader, ShopImportMapping mapping, ShopImportSheet sheet, string? fileName, string? by,
            CancellationToken cancellationToken)
        {
            foreach (var old in await context.ShopImports.Where(i => i.Status == ShopImportStatuses.Checking).ToListAsync(cancellationToken))
            {
                old.Status = ShopImportStatuses.Dropped;
                await context.RemoveImportRowsAsync(old.ShopImportId, cancellationToken);
            }
            var name = SiteTestimonials.CleanLine(fileName);
            var import = new ShopImport
            {
                ShopImportId = Guid.NewGuid(), Source = mapping.Source, FileName = name?.Length > ShopImport.MaxFileNameLength ? name[..ShopImport.MaxFileNameLength] : name,
                HeadingsJson = ShopImportReader.CellsJson(sheet.Headings), HeadingsKey = ShopImportFields.HeadingsKey(sheet.Headings), MappingJson = mapping.ToJson(),
                OptionsJson = new ShopImportOptions().ToJson(), By = SiteTestimonials.CleanLine(by), CreatedAt = reader.Now,
            };
            context.ShopImports.Add(import);
            context.ShopImportRows.AddRange(sheet.Rows.Select(r => new ShopImportRow { ShopImportRowId = Guid.NewGuid(), ShopImportId = import.ShopImportId, Number = r.Number, CellsJson = ShopImportReader.CellsJson(r.Cells) }));
            await context.SaveChangesAsync(cancellationToken);
            return await reader.ModelAsync(import, null, 1, cancellationToken);
        }
    }

    public static class ShopImportStore
    {
        /// <summary>Forgets what was in a file. The import's line in the list stays.</summary>
        public static async Task RemoveImportRowsAsync(this ElysianContext context, Guid importId, CancellationToken cancellationToken)
        {
            if (context.Database.IsRelational())
            {
                await context.ShopImportRows.Where(r => r.ShopImportId == importId).ExecuteDeleteAsync(cancellationToken);
                return;
            }
            context.ShopImportRows.RemoveRange(await context.ShopImportRows.Where(r => r.ShopImportId == importId).ToListAsync(cancellationToken));
        }

        public static ConflictException NotChecking(ShopImport import) => new(import.Status switch
        {
            ShopImportStatuses.Dropped => "A newer file took this one's place. Choose this file again to import it.",
            _ => "This import has already been started.",
        });
    }

    // ---- Looking it over

    [Authorize(Policy = PolicyNames.ProductRead)]
    public record GetShopImportsQuery : IRequest<ShopImportsModel>;

    public class GetShopImportsQueryHandler(ElysianContext context, ShopImportReader reader, ShopImportSources sources) : IRequestHandler<GetShopImportsQuery, ShopImportsModel>
    {
        public async Task<ShopImportsModel> Handle(GetShopImportsQuery request, CancellationToken cancellationToken)
        {
            var last = await context.ShopImports.AsNoTracking().Where(i => i.Status != ShopImportStatuses.Dropped).OrderByDescending(i => i.CreatedAt).Take(10).ToListAsync(cancellationToken);
            return new([.. last.Select(i => new ShopImportSummary(i.ShopImportId, sources.Find(i.Source)?.Title, i.FileName, i.Status, i.Items, i.Added, i.Updated, i.Skipped, i.Failed, i.CreatedAt, reader.UndoUntil(i), i.By))],
                Math.Max(0, ShopItem.MaxPerSite - await context.ShopItems.CountAsync(cancellationToken)), ShopItem.MaxPerSite);
        }
    }

    /// <param name="Show">Which of its items, while it is looked over: "all", "look" or "stopped"</param>
    [Authorize(Policy = PolicyNames.ProductRead)]
    public record GetShopImportQuery(Guid Id, string? Show = null, int Page = 1) : IRequest<ShopImportModel>;

    public class GetShopImportQueryHandler(ElysianContext context, ShopImportReader reader, IShopImportQueue queue, IMultiTenantContextAccessor<ElysianTenantInfo> tenant)
        : IRequestHandler<GetShopImportQuery, ShopImportModel>
    {
        /// <summary>One that has done nothing for this long has lost its place in the queue, and is put back in it</summary>
        public static readonly TimeSpan Stopped = TimeSpan.FromMinutes(5);

        public async Task<ShopImportModel> Handle(GetShopImportQuery request, CancellationToken cancellationToken)
        {
            var import = await reader.ImportAsync(request.Id, cancellationToken);
            if (ShopImportStatuses.Busy.Contains(import.Status) && import.StepAt < reader.Now - Stopped)
            {
                import.StepAt = reader.Now;
                await context.SaveChangesAsync(cancellationToken);
                await queue.EnqueueAsync(new(tenant.MultiTenantContext.TenantInfo!.Identifier!, import.ShopImportId), cancellationToken: cancellationToken);
            }
            return await reader.ModelAsync(import, request.Show, request.Page, cancellationToken);
        }
    }

    /// <param name="Field">One of <see cref="ShopImportFields"/>, or null for a column that isn't used</param>
    public sealed record ShopImportColumnInput(int Column, string? Field, Guid? LocationId = null);

    /// <summary>Saves how the columns are matched and what was chosen, and answers with what that makes of the file</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SaveShopImportCommand(Guid Id, IReadOnlyList<ShopImportColumnInput>? Columns, ShopImportOptions? Options, string? Show = null) : IRequest<ShopImportModel>;

    public class SaveShopImportCommandValidator : AbstractValidator<SaveShopImportCommand>
    {
        public SaveShopImportCommandValidator()
        {
            RuleFor(v => v.Options).Must(o => o == null || ShopImportDuplicates.All.Contains(o.Duplicates)).WithMessage("Choose what to do with items you already have.");
            RuleFor(v => v.Columns)
                .Must(c => (c ?? []).All(x => x.Field == null || ShopImportFields.Find(x.Field) != null)).WithMessage("Choose what each column is.")
                .Must(c => (c ?? []).Select(x => x.Column).Distinct().Count() == (c?.Count ?? 0)).WithMessage("A column can only be one thing.")
                .Must(c => (c ?? []).Where(x => x.Field != null && ShopImportFields.Find(x.Field) is { Many: false }).GroupBy(x => x.Field).All(g => g.Count() == 1))
                .WithMessage(v => $"Two columns are both {ShopImportFields.Find(v.Columns!.Where(x => ShopImportFields.Find(x.Field) is { Many: false }).GroupBy(x => x.Field).First(g => g.Count() > 1).Key)!.Title}. Only one can be.");
        }
    }

    public class SaveShopImportCommandHandler(ElysianContext context, ShopImportReader reader) : IRequestHandler<SaveShopImportCommand, ShopImportModel>
    {
        public async Task<ShopImportModel> Handle(SaveShopImportCommand request, CancellationToken cancellationToken)
        {
            var import = await reader.ImportAsync(request.Id, cancellationToken);
            if (import.Status != ShopImportStatuses.Checking)
            {
                throw ShopImportStore.NotChecking(import);
            }
            var locations = (await context.ShopLocationNamesAsync(cancellationToken)).Select(l => l.Id).ToHashSet();
            if (request.Options is { } options)
            {
                import.OptionsJson = (options with { LocationId = options.LocationId is { } id && locations.Contains(id) ? id : null }).ToJson();
            }
            if (request.Columns is { } columns)
            {
                var (mapping, width) = (ShopImportMapping.Read(import.MappingJson), ShopImportReader.Cells(import.HeadingsJson).Count);
                // What only a layout understands stays where the layout found it
                var own = mapping.Columns.Where(c => !ShopImportFields.Find(c.Field)!.Offered).ToList();
                var before = mapping.Columns.Select(c => (c.Column, c.Field)).ToList();
                var chosen = columns.Where(c => c.Field != null && c.Column >= 0 && c.Column < width && ShopImportFields.Find(c.Field)!.Offered && own.All(o => o.Column != c.Column))
                    // Those that were there keep their order, in which the first of several is the one looked at first
                    .OrderBy(c => before.IndexOf((c.Column, c.Field!)) is var at and >= 0 ? at : int.MaxValue).ThenBy(c => c.Column)
                    .Select(c => new ShopImportColumn(c.Column, c.Field!, c.Field == ShopImportFields.Count && c.LocationId is { } id && locations.Contains(id) ? id : null));
                import.MappingJson = (mapping with { By = ShopImportMatchedBy.Owner, Columns = [.. own, .. chosen] }).ToJson();
            }
            await context.SaveChangesAsync(cancellationToken);
            return await reader.ModelAsync(import, request.Show, 1, cancellationToken);
        }
    }

    /// <param name="Value">What to read in place of the cell: "" for nothing</param>
    public sealed record ShopImportFix(int Row, int Column, string? Value);

    /// <summary>Puts cells right, without changing the file: what was in them is kept beside what is read instead</summary>
    /// <param name="Suggested">Every fix that is suggested, together. Each is worked out again here, never taken from the page.</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record FixShopImportCommand(Guid Id, IReadOnlyList<ShopImportFix>? Fixes = null, bool Suggested = false, string? Show = null, int Page = 1) : IRequest<ShopImportModel>;

    public class FixShopImportCommandValidator : AbstractValidator<FixShopImportCommand>
    {
        public FixShopImportCommandValidator()
        {
            RuleFor(v => v.Fixes).Must(f => (f?.Count ?? 0) <= 500).WithMessage("That is too many at once.");
            RuleForEach(v => v.Fixes).Must(f => (f.Value?.Length ?? 0) <= ShopImportFiles.MaxCell).WithMessage("That is too long.");
        }
    }

    public class FixShopImportCommandHandler(ElysianContext context, ShopImportReader reader) : IRequestHandler<FixShopImportCommand, ShopImportModel>
    {
        public async Task<ShopImportModel> Handle(FixShopImportCommand request, CancellationToken cancellationToken)
        {
            var import = await reader.ImportAsync(request.Id, cancellationToken);
            if (import.Status != ShopImportStatuses.Checking)
            {
                throw ShopImportStore.NotChecking(import);
            }
            var rows = await context.ShopImportRows.Where(r => r.ShopImportId == import.ShopImportId).OrderBy(r => r.Number).ToListAsync(cancellationToken);
            var fixes = (request.Fixes ?? []).ToList();
            if (request.Suggested)
            {
                var (drafts, _) = await reader.CheckAsync(import, rows, cancellationToken);
                fixes.AddRange(drafts.SelectMany(d => d.Problems).Where(p => p.Fix != null && p.Column != null).Select(p => new ShopImportFix(p.Row, p.Column!.Value, p.Fix)));
            }
            var (byNumber, width) = (rows.ToDictionary(r => r.Number), ShopImportReader.Cells(import.HeadingsJson).Count);
            foreach (var row in fixes.Where(f => f.Column >= 0 && f.Column < width).GroupBy(f => f.Row))
            {
                if (byNumber.TryGetValue(row.Key, out var kept))
                {
                    var put = ShopImportReader.Fixes(kept.FixesJson) ?? [];
                    var cells = ShopImportReader.Cells(kept.CellsJson);
                    foreach (var fix in row)
                    {
                        put[fix.Column] = fix.Value ?? string.Empty;
                        if (fix.Column < cells.Count && cells[fix.Column] == put[fix.Column])
                        {
                            put.Remove(fix.Column);
                        }
                    }
                    kept.FixesJson = ShopImportReader.FixesJson(put);
                }
            }
            await context.SaveChangesAsync(cancellationToken);
            return await reader.ModelAsync(import, request.Show, request.Page, cancellationToken);
        }
    }

    // ---- Starting it, leaving it, undoing it

    /// <summary>Starts adding: what can't come in is set aside with its reason at once, and the rest is queued</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record StartShopImportCommand(Guid Id) : IRequest<ShopImportModel>;

    public class StartShopImportCommandHandler(ElysianContext context, ShopImportReader reader, IShopImportQueue queue, IMultiTenantContextAccessor<ElysianTenantInfo> tenant)
        : IRequestHandler<StartShopImportCommand, ShopImportModel>
    {
        public const string Busy = "Another import is still running. Start this one when it is done.";
        public const string NeedsName = "Say which column is the name of each item.";
        public const string Nothing = "There is nothing in this file to bring in. Look over what is listed, or choose another file.";

        public async Task<ShopImportModel> Handle(StartShopImportCommand request, CancellationToken cancellationToken)
        {
            var import = await reader.ImportAsync(request.Id, cancellationToken);
            if (import.Status != ShopImportStatuses.Checking)
            {
                throw ShopImportStore.NotChecking(import);
            }
            if (await context.ShopImports.AnyAsync(i => i.Status == ShopImportStatuses.Running, cancellationToken))
            {
                throw new ConflictException(Busy);
            }
            var mapping = ShopImportMapping.Read(import.MappingJson);
            if (mapping.Columns.All(c => c.Field != ShopImportFields.Name))
            {
                throw new ConflictException(NeedsName);
            }
            if (ShopImportReader.NeedsLocation(mapping, ShopImportOptions.Read(import.OptionsJson), await context.ShopLocationNamesAsync(cancellationToken)))
            {
                throw new ConflictException(ShopImportItems.NoLocation);
            }

            var rows = await context.ShopImportRows.Where(r => r.ShopImportId == import.ShopImportId).OrderBy(r => r.Number).ToListAsync(cancellationToken);
            var (drafts, _) = await reader.CheckAsync(import, rows, cancellationToken);
            if (drafts.All(d => d.Fate is ShopImportFates.Fail or ShopImportFates.Skip))
            {
                throw new ConflictException(Nothing);
            }
            var itemOf = drafts.SelectMany(d => d.Rows.Select(row => (row, d))).ToDictionary(x => x.row, x => x.d);
            foreach (var row in rows)
            {
                if (!itemOf.TryGetValue(row.Number, out var draft))
                {
                    // An example left in the template
                    (row.Item, row.State) = (-1, ShopImportRowStates.Skipped);
                    continue;
                }
                row.Item = draft.Index;
                if (draft.Fate == ShopImportFates.Skip)
                {
                    row.State = ShopImportRowStates.Skipped;
                }
                else if (draft.Fate == ShopImportFates.Fail)
                {
                    row.State = ShopImportRowStates.Failed;
                    row.Reason = ShopImportRunner.Reason(row.Number, draft);
                }
            }
            (import.Status, import.MappingUsed, import.StartedAt, import.StepAt) = (ShopImportStatuses.Running, true, reader.Now, reader.Now);
            (import.Items, import.Skipped, import.Failed) = (drafts.Count, drafts.Count(d => d.Fate == ShopImportFates.Skip), drafts.Count(d => d.Fate == ShopImportFates.Fail));
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Pressed twice, or in two windows: the other one started it
                context.ChangeTracker.Clear();
                return await reader.ModelAsync(await reader.ImportAsync(request.Id, cancellationToken), null, 1, cancellationToken);
            }
            catch (DbUpdateException ex) when (ex.InnerException?.Message.Contains(ShopImport.BusyIndex, StringComparison.Ordinal) == true)
            {
                throw new ConflictException(Busy);
            }
            await queue.EnqueueAsync(new(tenant.MultiTenantContext.TenantInfo!.Identifier!, import.ShopImportId), cancellationToken: cancellationToken);
            return await reader.ModelAsync(import, null, 1, cancellationToken);
        }
    }

    /// <summary>Leaves an import that wasn't started. Nothing was added, and what was in the file is forgotten.</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record DropShopImportCommand(Guid Id) : IRequest<bool>;

    public class DropShopImportCommandHandler(ElysianContext context, ShopImportReader reader) : IRequestHandler<DropShopImportCommand, bool>
    {
        public async Task<bool> Handle(DropShopImportCommand request, CancellationToken cancellationToken)
        {
            var import = await reader.ImportAsync(request.Id, cancellationToken);
            if (import.Status == ShopImportStatuses.Dropped)
            {
                return true;
            }
            if (import.Status != ShopImportStatuses.Checking)
            {
                throw ShopImportStore.NotChecking(import);
            }
            import.Status = ShopImportStatuses.Dropped;
            await context.SaveChangesAsync(cancellationToken);
            await context.RemoveImportRowsAsync(import.ShopImportId, cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
    }

    /// <summary>
    /// Takes out the items an import added, with the photos it fetched for them. One that has been changed or
    /// ordered since is kept and named. Items it updated stay as they are: what they were isn't known.
    /// </summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record UndoShopImportCommand(Guid Id) : IRequest<ShopImportModel>;

    public class UndoShopImportCommandHandler(ElysianContext context, ShopImportReader reader, ShopCatalogReader catalog, IShopImportQueue queue, IMultiTenantContextAccessor<ElysianTenantInfo> tenant)
        : IRequestHandler<UndoShopImportCommand, ShopImportModel>
    {
        public const string TooLate = "This import can't be undone any more. Its items can be deleted together on the Items page.";
        public const string Ordered = "It has been ordered.";

        public async Task<ShopImportModel> Handle(UndoShopImportCommand request, CancellationToken cancellationToken)
        {
            var import = await reader.ImportAsync(request.Id, cancellationToken);
            if (reader.UndoUntil(import) == null)
            {
                throw new ConflictException(TooLate);
            }
            var marks = (await context.ShopImportRows.AsNoTracking().Where(r => r.ShopImportId == import.ShopImportId && r.State == ShopImportRowStates.Added && r.ShopItemId != null)
                .Select(r => new { r.ShopItemId, r.Fingerprint }).Distinct().ToListAsync(cancellationToken)).ToDictionary(r => r.ShopItemId!.Value, r => r.Fingerprint);
            var ids = marks.Keys.ToList();
            var items = await context.ShopItems.Include(i => i.Variants).Where(i => ids.Contains(i.ShopItemId)).OrderBy(i => i.SortOrder).ToListAsync(cancellationToken);
            var sold = (await context.ShopOrders.SelectMany(o => o.Lines).Where(l => ids.Contains(l.ShopItemId)).Select(l => l.ShopItemId).Distinct().ToListAsync(cancellationToken)).ToHashSet();

            var kept = new List<ShopBulkSkipped>();
            var gone = new List<ShopItem>();
            foreach (var item in items)
            {
                if (sold.Contains(item.ShopItemId) || ShopImportWriter.Fingerprint(item) != marks[item.ShopItemId])
                {
                    kept.Add(new(item.ShopItemId, item.Name, sold.Contains(item.ShopItemId) ? Ordered : ShopBulk.ChangedSince));
                    continue;
                }
                gone.Add(item);
            }
            var shown = gone.Any(i => i.Status == ShopItemStatuses.Active);
            var goneIds = gone.Select(i => i.ShopItemId).ToHashSet();
            foreach (var item in gone)
            {
                item.IsDeleted = true;
                item.Variants.ForEach(v => v.IsDeleted = true);
            }
            // The photos it fetched, unless something that stays shows one too
            var links = await context.ShopItemPhotos.Where(l => goneIds.Contains(l.ShopItemId)).ToListAsync(cancellationToken);
            var fetched = (await context.ShopImportPhotos.AsNoTracking().Where(p => p.ShopImportId == import.ShopImportId && p.PhotoId != null).Select(p => p.PhotoId!.Value).Distinct().ToListAsync(cancellationToken)).ToHashSet();
            var linked = links.Select(l => l.PhotoId).Where(fetched.Contains).Distinct().ToList();
            var elsewhere = (await context.ShopItemPhotos.Where(l => linked.Contains(l.PhotoId) && !goneIds.Contains(l.ShopItemId)).Select(l => l.PhotoId).ToListAsync(cancellationToken)).ToHashSet();
            context.ShopItemPhotos.RemoveRange(links);
            foreach (var photo in await context.Photos.Where(p => linked.Contains(p.PhotoId)).ToListAsync(cancellationToken))
            {
                photo.IsDeleted |= !elsewhere.Contains(photo.PhotoId);
            }
            (import.Status, import.UndoneAt, import.StepAt) = (ShopImportStatuses.Undone, reader.Now, reader.Now);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                throw new ConflictException("Something changed while this was being undone. Reload the page and try again.");
            }
            var onSite = await catalog.PublishAsync(shown, cancellationToken);
            if (linked.Count > elsewhere.Count)
            {
                // Their files go after the site has stopped asking for them
                await queue.EnqueueAsync(new(tenant.MultiTenantContext.TenantInfo!.Identifier!, import.ShopImportId), cancellationToken: cancellationToken);
            }
            var model = await reader.ModelAsync(import, null, 1, cancellationToken);
            return model with { Kept = kept, OnSite = onSite ?? model.OnSite };
        }
    }

    // ---- Files for the owner

    /// <summary>The template: our own layout, with examples that are left out when it is imported</summary>
    [Authorize(Policy = PolicyNames.ProductRead)]
    public record GetShopImportTemplateQuery : IRequest<ShopItemsFile>;

    public class GetShopImportTemplateQueryHandler(ElysianContext context) : IRequestHandler<GetShopImportTemplateQuery, ShopItemsFile>
    {
        public async Task<ShopItemsFile> Handle(GetShopImportTemplateQuery request, CancellationToken cancellationToken) =>
            new("items-template.csv", ShopItemFiles.Template([.. (await context.ShopLocationNamesAsync(cancellationToken)).Select(l => l.Name)]));
    }

    /// <summary>The rows that didn't come in, as they were in the file, each with the reason: to put right and import again</summary>
    [Authorize(Policy = PolicyNames.ProductRead)]
    public record GetShopImportFailedQuery(Guid Id) : IRequest<ShopItemsFile>;

    public class GetShopImportFailedQueryHandler(ElysianContext context, ShopImportReader reader) : IRequestHandler<GetShopImportFailedQuery, ShopItemsFile>
    {
        public const string Why = "Why it wasn't imported";

        public async Task<ShopItemsFile> Handle(GetShopImportFailedQuery request, CancellationToken cancellationToken)
        {
            var import = await reader.ImportAsync(request.Id, cancellationToken);
            var rows = await context.ShopImportRows.AsNoTracking().Where(r => r.ShopImportId == import.ShopImportId && r.State == ShopImportRowStates.Failed).OrderBy(r => r.Number).ToListAsync(cancellationToken);
            var text = ShopItemFiles.Row([.. ShopImportReader.Cells(import.HeadingsJson), Why])
                + string.Concat(rows.Select(r => ShopItemFiles.Row([.. ShopImportReader.Cells(r.CellsJson), r.Reason ?? "Another row of the same item has a problem."])));
            return new("items-not-imported.csv", text);
        }
    }
}
