using Elysian.Application.Exceptions;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Scanners
{
    /// <summary>News the assistant read against what the person wrote about a stock</summary>
    /// <param name="Available">False where scanners aren't on for the site: nothing is shown</param>
    /// <param name="HostOn">False when reading is turned off for the whole site</param>
    /// <param name="On">The person's own switch, for all their notes</param>
    /// <param name="Warning">What is sent, shown beside the switch before it is turned on</param>
    /// <param name="LastNight">What came of the newest night, in a sentence; null before the first</param>
    public record ReasonReadingModel(bool Available, bool HostOn, bool On, string Explain, string Warning, string? HostNote, string? LastNight,
        IReadOnlyList<ReasonFindingModel> Findings);

    /// <param name="Stance">supports or contradicts</param>
    /// <param name="Quote">The item's own words, found in its text by code</param>
    /// <param name="Earlier">Read against an earlier version of what they wrote</param>
    public record ReasonFindingModel(string Stance, string Kind, string Quote, string Source, DateOnly Date, string? Url, bool Earlier);

    public static class ReasonWords
    {
        public const string Explain = "Overnight, new headlines and filing passages about stocks you wrote a reason for are labelled as supporting it or going against "
            + "it. The words in quotes are the item's own, found in its text by code. A label changes nothing else. It shares your briefings' monthly limit.";

        public const string Warning = "This sends what you typed in both boxes to the assistant, with the public headlines and filings. It never adds your shares, amounts "
            + "or accounts. Anything you typed yourself, including an amount, is sent as you wrote it.";

        public static string Last(ScanReading row)
        {
            var day = ScannerWords.Date(row.Day);
            if (row.State == ScanReading.Sent) return $"The night of {day} is with the assistant. Its labels appear when the answers come back, usually within the hour.";
            if (row.State == ScanReading.Expired) return $"The night of {day} had no answer within a day, so nothing was read and nothing was charged.";
            if (row.State == ScanReading.Skipped)
            {
                return row.Note switch
                {
                    ScanReader.NoteLimit => $"The night of {day} wasn't read: this month's limit is reached.",
                    ScanReader.NoteSiteLimit => $"The night of {day} wasn't read: the site's limit for the month is reached.",
                    _ => $"The night of {day} had no news about the stocks you wrote about.",
                };
            }
            if (ScanReader.Read<ReadingCounts>(row.CountsJson) is not { } counts) return $"The night of {day} was read.";
            var line = $"The night of {day}: {ScannerWords.Count(counts.Items, "item", "items")} read for {ScannerWords.Count(counts.Signals, "stock", "stocks")}, "
                + $"{counts.Contradicts} labelled against your reasons and {counts.Supports} for.";
            var unread = counts.Declined + counts.Unanswered;
            return unread == 0 ? line : line + $" {ScannerWords.Count(unread, "stock", "stocks")} went unread.";
        }
    }

    /// <summary>The switch, and what was found in the last 30 days about one stock</summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetReasonReadingQuery(string Symbol) : IRequest<ReasonReadingModel>;

    public class GetReasonReadingQueryValidator : AbstractValidator<GetReasonReadingQuery>
    {
        public GetReasonReadingQueryValidator()
        {
            RuleFor(q => q.Symbol).Must(s => InvestmentMath.IsSymbol(s?.Trim().ToUpperInvariant())).WithMessage(StockNotes.SymbolMessage);
        }
    }

    public class GetReasonReadingQueryHandler(ElysianContext context, ScannerPages pages, ScanReader reader, TimeProvider clock)
        : IRequestHandler<GetReasonReadingQuery, ReasonReadingModel>
    {
        public const int DaysShown = 30;
        public const int MostShown = 20;

        public async Task<ReasonReadingModel> Handle(GetReasonReadingQuery request, CancellationToken cancellationToken)
        {
            if (!pages.Available) return new(false, false, false, "", "", null, null, []);
            var userId = pages.UserId;
            var symbol = InvestmentMath.Normalize(request.Symbol);
            var since = MarketTime.NewYorkDate(clock.GetUtcNow()).AddDays(-DaysShown);
            var found = await context.StockNoteReadings.AsNoTracking().Where(r => r.UserId == userId && r.StockNote.Symbol == symbol && r.ReadOn >= since)
                .OrderByDescending(r => r.SourceDate).ThenByDescending(r => r.StockNoteReadingId).Take(MostShown)
                .Select(r => new ReasonFindingModel(r.Stance, r.Kind, r.Quote, r.Source, r.SourceDate, r.Url, r.Version != r.StockNote.CurrentVersion)).ToListAsync(cancellationToken);
            var last = await context.ScanReadings.AsNoTracking().Where(r => r.UserId == userId && r.Kind == ScanReading.Reasons)
                .OrderByDescending(r => r.Day).FirstOrDefaultAsync(cancellationToken);
            return new(true, reader.HostOn, await reader.ReasonsOnAsync(userId, cancellationToken), ReasonWords.Explain, ReasonWords.Warning,
                reader.HostOn ? null : ReadingWords.HostOff, last == null ? null : ReasonWords.Last(last), found);
        }
    }

    /// <summary>"Let the assistant read my reasons", for all the person's notes, from the next evening on. Off, nothing more is sent; a night already sent is still collected.</summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record SaveReasonReadingCommand(string Symbol, bool On) : IRequest<ReasonReadingModel>;

    public class SaveReasonReadingCommandValidator : AbstractValidator<SaveReasonReadingCommand>
    {
        public SaveReasonReadingCommandValidator()
        {
            RuleFor(q => q.Symbol).Must(s => InvestmentMath.IsSymbol(s?.Trim().ToUpperInvariant())).WithMessage(StockNotes.SymbolMessage);
        }
    }

    public class SaveReasonReadingCommandHandler(ElysianContext context, ScannerPages pages, ISender sender, TimeProvider clock)
        : IRequestHandler<SaveReasonReadingCommand, ReasonReadingModel>
    {
        public async Task<ReasonReadingModel> Handle(SaveReasonReadingCommand request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var userId = pages.UserId;
            var row = await context.ScanSettings.FirstOrDefaultAsync(s => s.UserId == userId, cancellationToken);
            if (row == null)
            {
                row = new ScanSettings { UserId = userId };
                context.ScanSettings.Add(row);
            }
            if (row.Reasons != request.On || row.ScanSettingsId == 0)
            {
                row.Reasons = request.On;
                row.UpdatedAt = clock.GetUtcNow();
                await context.SaveChangesAsync(cancellationToken);
            }
            return await sender.Send(new GetReasonReadingQuery(request.Symbol), cancellationToken);
        }
    }

    /// <summary>
    /// The person's live signals by stock, scanner, state or day, newest first: what the scanner pages show, for a
    /// question that crosses them.
    /// </summary>
    /// <param name="Key">A scanner's key, as the scanner pages use it</param>
    /// <param name="Open">True for signals still open, false for closed ones, null for both</param>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record FindSignalsQuery(string? Symbol, string? Key, bool? Open, DateOnly? From, DateOnly? To, int Most) : IRequest<FoundSignalsModel>;

    /// <param name="Total">How many match, when more than are listed</param>
    /// <param name="Scanners">The person's scanners by key and name</param>
    public record FoundSignalsModel(IReadOnlyList<SignalLineModel> Signals, int Total, IReadOnlyList<(string Key, string Name, int? ScannerId, bool On)> Scanners);

    public class FindSignalsQueryHandler(ElysianContext context, ScannerPages pages) : IRequestHandler<FindSignalsQuery, FoundSignalsModel>
    {
        public async Task<FoundSignalsModel> Handle(FindSignalsQuery request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var userId = pages.UserId;
            var scanners = await pages.ScannersAsync(cancellationToken, withArchived: true);
            var list = scanners.Select(s => (s.Key, s.Name, s.ScannerId, s.On)).ToList();
            int? scannerId = null;
            if (!string.IsNullOrWhiteSpace(request.Key))
            {
                var scanner = scanners.FirstOrDefault(s => s.Key == request.Key) ?? throw new NotFoundException();
                if (scanner.ScannerId == null) return new([], 0, list);
                scannerId = scanner.ScannerId;
            }
            var symbol = string.IsNullOrWhiteSpace(request.Symbol) ? null : InvestmentMath.Normalize(request.Symbol);
            var (open, from, to) = (request.Open, request.From, request.To);
            System.Linq.Expressions.Expression<Func<SignalOutcome, bool>> which = o => (symbol == null || o.Signal.Symbol == symbol)
                && (scannerId == null || o.Signal.ScannerId == scannerId) && (open == null || (o.State != OutcomeStates.Closed) == open)
                && (from == null || o.Signal.FiredOn >= from) && (to == null || o.Signal.FiredOn <= to);
            var total = await context.SignalOutcomes.AsNoTracking().Where(o => o.UserId == userId && o.Signal.Source == Signal.Live).Where(which).CountAsync(cancellationToken);
            return new(await pages.SignalsAsync(which, Math.Clamp(request.Most, 1, 50), cancellationToken), total, list);
        }
    }
}
