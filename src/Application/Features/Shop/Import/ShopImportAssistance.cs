using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Shop
{
    // ---- What is asked, and what can be answered

    /// <param name="Samples">A few of its cells, cut short</param>
    public sealed record ShopImportAskColumn(int Column, string Heading, IReadOnlyList<string> Samples);

    public sealed record ShopImportAskCell(int Id, string Field, string Problem, string Found, string Item);

    public sealed record ShopImportSaidColumn(int Column, string Field, bool Sure);

    public sealed record ShopImportSaidCell(int Id, string Value);

    /// <param name="Answer">What was said, or null for no answer: slow, refused, cut short or unreadable</param>
    public sealed record ShopImportSaid<T>(IReadOnlyList<T>? Answer, AssistantOutcome Outcome, string? Model = null, int InputTokens = 0, int OutputTokens = 0);

    /// <summary>
    /// Asks Claude which column is which, and what an unreadable cell was meant to say. What it says is only ever a
    /// suggestion: it is checked against our own lists and rules here, and its owner accepts it.
    /// </summary>
    public interface IShopImportAssistant
    {
        /// <summary>False with no key, or switched off</summary>
        bool Available { get; }

        /// <summary>How many of each kind of request a shop may make in a day</summary>
        int PerDay { get; }

        Task<ShopImportSaid<ShopImportSaidColumn>> MatchAsync(IReadOnlyList<ShopImportAskColumn> columns, CancellationToken cancellationToken = default);

        Task<ShopImportSaid<ShopImportSaidCell>> FixAsync(IReadOnlyList<ShopImportAskCell> cells, CancellationToken cancellationToken = default);
    }

    /// <summary>A cell the assistant had an idea for. Offered only while the column and what is in the cell are what they were.</summary>
    public sealed record ShopImportSuggestion(int Row, int Column, string Field, string Found, string Value)
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        public static string ToJson(IReadOnlyList<ShopImportSuggestion> all) => JsonSerializer.Serialize(all, Json);

        public static IReadOnlyList<ShopImportSuggestion> Read(string? json) => json == null ? [] : JsonSerializer.Deserialize<List<ShopImportSuggestion>>(json, Json) ?? [];
    }

    /// <summary>The assistant's part in an import: what it is sent, how often, and what of its answer is used</summary>
    public partial class ShopImportAssistance(ElysianContext context, IShopImportAssistant? assistant = null, TimeProvider? timeProvider = null)
    {
        /// <summary>Whose requests these are in the usage table: the shop's, not one person's</summary>
        public const string User = "shop-import";
        public const string MatchPrompt = "shop-import-match-1", FixPrompt = "shop-import-fix-1";
        public const int SampleRows = 5, MostCells = 50, MostText = 120;

        /// <summary>The columns as the assistant matches them, or null to go by their names</summary>
        /// <param name="named">What their names alone say</param>
        public async Task<IReadOnlyList<ShopImportColumn>?> MatchAsync(ShopImportSheet sheet, IReadOnlyList<ShopImportColumn> named, IReadOnlyList<ShopLocationName> locations, CancellationToken cancellationToken)
        {
            // Every column has a name we know: there is nothing to ask
            if (named.Count(c => c.Sure) == sheet.Headings.Count && named.Any(c => c.Field == ShopImportFields.Name))
            {
                return null;
            }
            var ask = sheet.Headings.Select((heading, i) => new ShopImportAskColumn(i, Cut(heading), [.. sheet.Rows.Select(r => r.Cells[i]).Where(c => c.Length > 0).Take(SampleRows).Select(Cut)]))
                .Where(c => !Personal(sheet, c.Column)).ToList();
            if (ask.Count == 0 || await AskAsync(MatchPrompt, a => a.MatchAsync(ask, cancellationToken), cancellationToken) is not { } said)
            {
                return null;
            }

            var sent = ask.Select(c => c.Column).ToHashSet();
            var (columns, taken, seen) = (new List<ShopImportColumn>(), new HashSet<string>(), new HashSet<int>());
            foreach (var one in said)
            {
                if (sent.Contains(one.Column) && ShopImportFields.Find(one.Field) is { Offered: true } field && !seen.Contains(one.Column) && (field.Many || taken.Add(field.Key)))
                {
                    seen.Add(one.Column);
                    // Which of the shop's locations a count is for is read from its heading, not guessed
                    columns.Add(new(one.Column, field.Key, field.Key == ShopImportFields.Count ? named.FirstOrDefault(n => n.Column == one.Column)?.LocationId : null, one.Sure));
                }
            }
            if (columns.Count == 0)
            {
                return null;
            }
            // What wasn't sent, and a name it didn't find, still go by the headings
            columns.AddRange(named.Where(n => !seen.Contains(n.Column) && (!sent.Contains(n.Column) || n.Field == ShopImportFields.Name) && (ShopImportFields.Find(n.Field)!.Many || taken.Add(n.Field))));
            return [.. columns.OrderBy(c => c.Column)];
        }

        /// <summary>An idea for each cell that can't be read and that we have none for. Each is read again as if it were typed, and dropped if it doesn't pass.</summary>
        public async Task<IReadOnlyList<ShopImportSuggestion>> FixAsync(IReadOnlyList<ShopImportDraft> drafts, ShopImportMapping mapping, CancellationToken cancellationToken)
        {
            var asked = drafts.SelectMany(d => d.Problems.Where(p => p is { Stops: true, Fix: null or "", Column: not null, Found.Length: > 0 }).Select(p => (Draft: d, Problem: p, mapping.Columns.FirstOrDefault(c => c.Column == p.Column)?.Field)))
                .Where(a => a.Field != null && Reads(a.Field) != null && !a.Problem.Message.StartsWith(ShopImportText.OtherMoney, StringComparison.Ordinal)).Take(MostCells).ToList();
            if (asked.Count == 0)
            {
                return [];
            }
            var ask = asked.Select((a, i) => new ShopImportAskCell(i, a.Field!, a.Problem.Message, Cut(a.Problem.Found!), Cut(a.Draft.Name))).ToList();
            var said = await AskAsync(FixPrompt, a => a.FixAsync(ask, cancellationToken), cancellationToken);
            return [.. (said ?? []).Where(s => s.Id >= 0 && s.Id < asked.Count).DistinctBy(s => s.Id)
                .Select(s => (s.Value, Of: asked[s.Id])).Where(s => s.Value.Length is > 0 and <= MostText && Reads(s.Of.Field!)!(s.Value))
                .Select(s => new ShopImportSuggestion(s.Of.Problem.Row, s.Of.Problem.Column!.Value, s.Of.Field!, s.Of.Problem.Found!, s.Value))];
        }

        /// <summary>The kinds of cell it may suggest something for, and whether a suggestion can be read. Never a code: a guess there is somebody else's product.</summary>
        private static Func<string, bool>? Reads(string field) => field switch
        {
            ShopImportFields.Price or ShopImportFields.SalePrice or ShopImportFields.BeforePrice or ShopImportFields.Cost => t => ShopImportText.Money(t) is { Problem: null, Value: not null },
            ShopImportFields.Count or ShopImportFields.LowStock => t => ShopImportText.Count(t) is { Problem: null, Value: not null },
            ShopImportFields.SaleStarts or ShopImportFields.SaleEnds => t => ShopImportText.Date(t) is { Problem: null, Value: not null },
            _ => null,
        };

        private async Task<IReadOnlyList<T>?> AskAsync<T>(string prompt, Func<IShopImportAssistant, Task<ShopImportSaid<T>>> ask, CancellationToken cancellationToken)
        {
            if (assistant is not { Available: true })
            {
                return null;
            }
            var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
            var today = DateOnly.FromDateTime(now.UtcDateTime);
            if (await context.AssistantUsages.CountAsync(u => u.UserId == User && u.LocalDate == today && u.PromptVersion == prompt, cancellationToken) >= assistant.PerDay)
            {
                return null;
            }
            var watch = Stopwatch.StartNew();
            var said = await ask(assistant);
            // Counts and nothing from the file
            context.AssistantUsages.Add(new AssistantUsage
            {
                UserId = User, LocalDate = today, StartedAt = now, FinishedAt = now + watch.Elapsed, Outcome = said.Outcome, Model = said.Model, PromptVersion = prompt,
                InputTokens = said.InputTokens, OutputTokens = said.OutputTokens, DurationMs = (int)Math.Min(int.MaxValue, watch.ElapsedMilliseconds),
            });
            await context.SaveChangesAsync(cancellationToken);
            return said.Answer;
        }

        private static string Cut(string text) => text.Length > MostText ? text[..MostText] : text;

        /// <summary>A column that may hold people's addresses or numbers: it is matched by its name, and never sent</summary>
        private static bool Personal(ShopImportSheet sheet, int column)
        {
            var key = ShopImportFields.Key(sheet.Headings[column]);
            return PersonalNames.Any(key.Contains) || sheet.Rows.Take(200).Any(r => Email().IsMatch(r.Cells[column]) || Phone().IsMatch(r.Cells[column].Trim()));
        }

        private static readonly string[] PersonalNames = ["email", "phone", "mobile", "customer", "contact", "supplier", "vendor", "address1", "street"];

        [GeneratedRegex(@"[^\s@]+@[^\s@]+\.[^\s@]+")]
        private static partial Regex Email();

        // With the marks people put in one: twelve bare digits are a barcode
        [GeneratedRegex(@"^(\+\d[\d\s().-]{7,}|\(?\d{3}\)?[\s.-]+\d{3}[\s.-]+\d{4})$")]
        private static partial Regex Phone();
    }

    /// <summary>
    /// Asks the assistant about the cells nobody could read. The page sends this once it is drawn, so looking the
    /// file over never waits for it.
    /// </summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SuggestShopImportCommand(Guid Id, string? Show = null, int Page = 1) : IRequest<ShopImportModel>;

    public class SuggestShopImportCommandHandler(ElysianContext context, ShopImportReader reader, ShopImportAssistance assistance) : IRequestHandler<SuggestShopImportCommand, ShopImportModel>
    {
        public async Task<ShopImportModel> Handle(SuggestShopImportCommand request, CancellationToken cancellationToken)
        {
            var import = await reader.ImportAsync(request.Id, cancellationToken);
            // Once for a file: what it had no idea for the first time, it has none for the second
            if (import.Status == ShopImportStatuses.Checking && import.SuggestionsJson == null)
            {
                var (drafts, _) = await reader.CheckAsync(import, await reader.RowsAsync(import.ShopImportId, cancellationToken), cancellationToken);
                import.SuggestionsJson = ShopImportSuggestion.ToJson(await assistance.FixAsync(drafts, ShopImportMapping.Read(import.MappingJson), cancellationToken));
                await context.SaveChangesAsync(cancellationToken);
            }
            return await reader.ModelAsync(import, request.Show, request.Page, cancellationToken);
        }
    }
}
