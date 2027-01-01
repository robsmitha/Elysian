using Elysian.Application.Exceptions;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Investments.Queries
{
    /// <summary>The signed-in person's note on a stock, with their checks run now; empty when they have written none</summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetStockNoteQuery(string Symbol) : IRequest<StockNoteModel>;

    public class GetStockNoteQueryValidator : AbstractValidator<GetStockNoteQuery>
    {
        public GetStockNoteQueryValidator()
        {
            RuleFor(q => q.Symbol).Must(s => InvestmentMath.IsSymbol(s?.Trim().ToUpperInvariant())).WithMessage(StockNotes.SymbolMessage);
        }
    }

    public class GetStockNoteQueryHandler(StockNotes notes) : IRequestHandler<GetStockNoteQuery, StockNoteModel>
    {
        public Task<StockNoteModel> Handle(GetStockNoteQuery request, CancellationToken cancellationToken) => notes.ModelAsync(InvestmentMath.Normalize(request.Symbol), cancellationToken);
    }

    /// <param name="Value">A price in today's share units, or a percent; nothing for a filing check</param>
    public record StockCheckInput(string Kind, decimal? Value);

    /// <summary>
    /// Saves what the person wrote about a stock as its next version. Every version stays; saving the same thing again
    /// makes none.
    /// </summary>
    /// <param name="Version">The version the person was editing, 0 for the first</param>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record SaveStockNoteCommand(string Symbol, string? Why, string? ChangeMind, DateOnly? ReviewOn, List<StockCheckInput>? Checks, int Version) : IRequest<StockNoteModel>;

    public class SaveStockNoteCommandValidator : AbstractValidator<SaveStockNoteCommand>
    {
        public SaveStockNoteCommandValidator()
        {
            RuleFor(c => c.Symbol).Must(s => InvestmentMath.IsSymbol(s?.Trim().ToUpperInvariant())).WithMessage(StockNotes.SymbolMessage);
            RuleFor(c => c.Why).Must(Fits).WithMessage($"Keep why you own it to {StockNoteVersion.MostWords:#,##0} characters.");
            RuleFor(c => c.ChangeMind).Must(Fits).WithMessage($"Keep what would change your mind to {StockNoteVersion.MostWords:#,##0} characters.");
            RuleFor(c => c).Must(c => !string.IsNullOrWhiteSpace(c.Why) || !string.IsNullOrWhiteSpace(c.ChangeMind) || c.ReviewOn != null || c.Checks is { Count: > 0 })
                .WithMessage("Write something first, or delete the note.").OverridePropertyName("Why");
            RuleFor(c => c.Checks).Must(c => c == null || c.Count <= StockChecks.Most).WithMessage($"A stock can have {StockChecks.Most} checks.");
            RuleForEach(c => c.Checks).Must(Valid)
                .WithMessage("A price check needs a price above $0. A growth or margin check needs a percent from -100 to 1,000.");
            RuleFor(c => c.Checks).Must(c => c == null || c.Where(x => x != null).Distinct().Count() == c.Count).WithMessage("Two of the checks are the same.");
        }

        private static bool Fits(string? text) => text == null || text.Trim().Length <= StockNoteVersion.MostWords;

        private static bool Valid(StockCheckInput check) => check != null && (StockCheckKinds.IsPrice(check.Kind) ? check.Value is > 0 and <= 10_000_000
            : StockCheckKinds.IsFigure(check.Kind) ? check.Value is >= -100 and <= 1000
            : check.Kind == StockCheckKinds.WarningFiling);
    }

    public class SaveStockNoteCommandHandler(ElysianContext context, StockNotes notes, IMarketData market, TimeProvider clock)
        : IRequestHandler<SaveStockNoteCommand, StockNoteModel>
    {
        public async Task<StockNoteModel> Handle(SaveStockNoteCommand request, CancellationToken cancellationToken)
        {
            var symbol = InvestmentMath.Normalize(request.Symbol);
            var now = clock.GetUtcNow();
            var today = MarketTime.NewYorkDate(now);
            var note = await context.StockNotes.FirstOrDefaultAsync(n => n.UserId == notes.UserId && n.Symbol == symbol, cancellationToken);
            if ((note?.CurrentVersion ?? 0) != request.Version) throw new ConflictException(StockNotes.ChangedMessage);
            if (note == null)
            {
                var (owned, watching) = await notes.PlaceAsync(symbol, cancellationToken);
                if (!owned && !watching) throw new ConflictException($"You can write about stocks you hold or watch. Add {symbol} to your watch list first.");
            }

            var before = note == null ? null
                : await context.StockNoteVersions.AsNoTracking().FirstAsync(v => v.StockNoteId == note.StockNoteId && v.Version == note.CurrentVersion, cancellationToken);
            if (request.ReviewOn is DateOnly day && day != before?.ReviewOn && (day < today || day > today.AddYears(10)))
            {
                throw new ConflictException("Pick a day to look again that hasn't passed.");
            }
            var old = before == null ? [] : StockChecks.Parse(before.ChecksJson);
            var splits = old.Any(c => StockCheckKinds.IsPrice(c.Kind)) ? (await market.GetClosesAsync(symbol, old.Min(c => c.SetOn), cancellationToken)).Splits : [];
            var checks = StockChecks.Merge((request.Checks ?? []).Select(c => (c.Kind, c.Value is decimal v ? Math.Round(v, 4, MidpointRounding.AwayFromZero) : (decimal?)null)), old, splits, today);
            var version = new StockNoteVersion
            {
                UserId = notes.UserId,
                Version = request.Version + 1,
                Why = request.Why?.Trim() ?? "",
                ChangeMind = request.ChangeMind?.Trim() ?? "",
                ReviewOn = request.ReviewOn,
                ChecksJson = StockChecks.Serialize(checks),
                CreatedAt = now,
            };
            if (before != null && before.Why == version.Why && before.ChangeMind == version.ChangeMind && before.ReviewOn == version.ReviewOn && old.SequenceEqual(checks))
            {
                return await notes.ModelAsync(symbol, cancellationToken);
            }

            note ??= context.StockNotes.Add(new StockNote { UserId = notes.UserId, Symbol = symbol, CreatedAt = now }).Entity;
            note.CurrentVersion = version.Version;
            note.UpdatedAt = now;
            version.StockNote = note;
            context.StockNoteVersions.Add(version);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Saved twice at once from two taps or two tabs: the unique index kept one
                throw new ConflictException(StockNotes.ChangedMessage);
            }
            return await notes.ModelAsync(symbol, cancellationToken);
        }
    }

    /// <summary>Deletes the person's note on a stock and every earlier version. Deleting one that isn't there is fine.</summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record DeleteStockNoteCommand(string Symbol) : IRequest;

    public class DeleteStockNoteCommandHandler(ElysianContext context, StockNotes notes) : IRequestHandler<DeleteStockNoteCommand>
    {
        public async Task Handle(DeleteStockNoteCommand request, CancellationToken cancellationToken)
        {
            var symbol = InvestmentMath.Normalize(request.Symbol ?? "");
            var note = await context.StockNotes.Include(n => n.Versions).FirstOrDefaultAsync(n => n.UserId == notes.UserId && n.Symbol == symbol, cancellationToken);
            if (note == null) return;
            context.StockNotes.Remove(note);
            await context.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>
    /// The signed-in person's notes and what their checks say, for the stock's page and the digest. The person's words
    /// go only to the page.
    /// </summary>
    public class StockNotes(ElysianContext context, IMarketData market, IFilingData filings, ISender sender, IClaimsPrincipalAccessor principal, TimeProvider clock)
    {
        public const string SymbolMessage = "A symbol is 1 to 12 letters, numbers, dots or dashes, such as AAPL or BRK.B.";
        public const string ChangedMessage = "This note changed since you opened it. Reload the page to see what it says now.";

        /// <summary>Earlier versions the page shows</summary>
        public const int MostEarlier = 20;

        public string UserId => principal.UserId!;

        public async Task<(bool Owned, bool Watching)> PlaceAsync(string symbol, CancellationToken cancellationToken)
        {
            var (owned, watching) = await PlacesAsync(cancellationToken);
            return (owned.Contains(symbol), watching.Contains(symbol));
        }

        private async Task<(HashSet<string> Owned, HashSet<string> Watching)> PlacesAsync(CancellationToken cancellationToken)
        {
            var lots = await HoldingLots.ForUserAsync(context, UserId, cancellationToken);
            var watch = await WatchList.ForUserAsync(context, UserId, cancellationToken);
            return ([.. lots.Where(l => l.Ticker != null && l.Quantity > 0).Select(l => InvestmentMath.Normalize(l.Ticker!))], [.. watch.Select(w => w.Symbol)]);
        }

        public async Task<StockNoteModel> ModelAsync(string symbol, CancellationToken cancellationToken)
        {
            var (owned, watching) = await PlaceAsync(symbol, cancellationToken);
            var versions = await context.StockNoteVersions.AsNoTracking().Where(v => v.UserId == UserId && v.StockNote.Symbol == symbol)
                .OrderByDescending(v => v.Version).Take(MostEarlier + 1).ToListAsync(cancellationToken);
            if (versions.Count == 0) return new StockNoteModel(symbol, owned, watching, 0, "", "", null, false, [], null, [], StockChecks.Most);

            var now = versions[0];
            var today = MarketTime.NewYorkDate(clock.GetUtcNow());
            var results = await RunAsync(symbol, StockChecks.Parse(now.ChecksJson), today, cancellationToken);
            return new StockNoteModel(symbol, owned, watching, now.Version, now.Why, now.ChangeMind, now.ReviewOn, now.ReviewOn <= today,
                [.. results.Select(r => new StockCheckModel(r.Check.Kind, r.Value, StockChecks.Words(r.Check.Kind, r.Value), r.State, r.Detail, r.Since))],
                now.CreatedAt,
                [.. versions.Skip(1).Select(v => new StockNoteVersionModel(v.Version, v.CreatedAt, v.Why, v.ChangeMind, v.ReviewOn,
                    [.. StockChecks.Parse(v.ChecksJson).Select(c => StockChecks.Words(c.Kind, c.Value))]))],
                StockChecks.Most);
        }

        /// <summary>The stocks the person has written a reason for</summary>
        public static Task<List<string>> WrittenAsync(ElysianContext context, string userId, CancellationToken cancellationToken) =>
            context.StockNoteVersions.AsNoTracking().Where(v => v.UserId == userId && v.Version == v.StockNote.CurrentVersion && v.Why != "")
                .Select(v => v.StockNote.Symbol).OrderBy(s => s).ToListAsync(cancellationToken);

        /// <summary>What code found in the notes on stocks the person still holds or watches: checks met now, and days to look again that have come. None of their words.</summary>
        public async Task<List<StockReasonFact>> FactsAsync(DateOnly today, CancellationToken cancellationToken)
        {
            var (owned, watching) = await PlacesAsync(cancellationToken);
            var current = await context.StockNoteVersions.AsNoTracking().Where(v => v.UserId == UserId && v.Version == v.StockNote.CurrentVersion)
                .Select(v => new { v.StockNoteId, v.StockNote.Symbol, v.ChecksJson, v.ReviewOn }).OrderBy(v => v.Symbol).ToListAsync(cancellationToken);
            var facts = new List<StockReasonFact>();
            foreach (var note in current.Where(n => owned.Contains(n.Symbol) || watching.Contains(n.Symbol)))
            {
                foreach (var met in (await RunAsync(note.Symbol, StockChecks.Parse(note.ChecksJson), today, cancellationToken)).Where(r => r.State == StockCheckStates.Met))
                {
                    // Met before it was set: the page said so when it was saved
                    if (met.Since < met.Check.SetOn) continue;
                    facts.Add(new StockReasonFact(note.Symbol, $"reason:{note.StockNoteId}:{met.Check.Id}{(met.Event == null ? "" : $":{met.Event}")}",
                        $"{note.Symbol}: a check you set was met. {StockChecks.Words(met.Check.Kind, met.Value)}. {met.Detail}", met.Since!.Value, met.Event == null));
                }
                if (note.ReviewOn is DateOnly day && day <= today)
                {
                    facts.Add(new StockReasonFact(note.Symbol, $"reason:{note.StockNoteId}:look:{day:yyyy-MM-dd}",
                        $"{note.Symbol}: you asked to look at your reasons again on {StockChecks.Day(day)}.", day, false));
                }
            }
            return facts;
        }

        private async Task<List<StockCheckResult>> RunAsync(string symbol, List<StockCheck> checks, DateOnly today, CancellationToken cancellationToken)
        {
            if (checks.Count == 0) return [];
            var history = checks.Any(c => StockCheckKinds.IsPrice(c.Kind))
                ? await market.GetClosesAsync(symbol, checks.Min(c => c.SetOn).AddDays(-10), cancellationToken) : new PriceHistory([], []);

            CompanyFiguresModel? figures = null;
            if (checks.Any(c => StockCheckKinds.IsFigure(c.Kind)))
            {
                List<string> wanted = ["revenue"];
                if (checks.Any(c => c.Kind == StockCheckKinds.GrossMarginBelow)) wanted.Add("gross_profit");
                if (checks.Any(c => c.Kind == StockCheckKinds.OperatingMarginBelow)) wanted.Add("operating_income");
                figures = await sender.Send(new GetCompanyFiguresQuery(symbol, wanted, FigureMath.Quarters, FigureMath.MaxPeriods, false), cancellationToken);
            }

            IReadOnlyList<CompanyFiling>? filed = null;
            if (checks.Any(c => c.Kind == StockCheckKinds.WarningFiling))
            {
                filed = (await filings.GetAsync([symbol], MarketCaller.Page, cancellationToken)).Values.GetValueOrDefault(symbol);
            }
            return [.. checks.Select(c => StockCheckKinds.IsPrice(c.Kind) ? StockChecks.ByPrice(c, history, today)
                : StockCheckKinds.IsFigure(c.Kind) ? StockChecks.ByFigures(c, figures, today)
                : StockChecks.ByFilings(c, filed, today))];
        }
    }

    /// <summary>Something code found in a person's note, for the digest. Never their words.</summary>
    /// <param name="Since">The day it was first known, this time round</param>
    /// <param name="Quiet">A price crossing a level: told again only after a while</param>
    public record StockReasonFact(string Symbol, string Key, string Text, DateOnly Since, bool Quiet);

    /// <summary>What a digest may tell about the person's reasons: checks met and days to look again. What was told already is left to the digest.</summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetStockReasonFactsQuery(DateOnly Today) : IRequest<List<StockReasonFact>>;

    public class GetStockReasonFactsQueryHandler(StockNotes notes) : IRequestHandler<GetStockReasonFactsQuery, List<StockReasonFact>>
    {
        public Task<List<StockReasonFact>> Handle(GetStockReasonFactsQuery request, CancellationToken cancellationToken) => notes.FactsAsync(request.Today, cancellationToken);
    }
}
