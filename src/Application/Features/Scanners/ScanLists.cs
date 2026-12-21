using System.Text.Json.Nodes;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Scanners
{
    // The settings page (robsmitha.com docs/market-scanners-plan.md, "Settings"): which lists each scanner runs
    // over, and the person's own lists. A list is only a set of symbols; what a scanner finds on it is recorded like
    // any other signal.

    public static class ListWords
    {
        public const string Holdings = "What you hold";
        public const string HoldingsExplain = "Every stock and fund in your accounts that has a live price.";
        public const string Watch = "Your watch list";
        public const string WatchExplain = "The stocks and funds you follow on the Investments page.";
        public const string Sectors = "The 11 sector funds";
        public const string SectorsExplain = "One fund for each sector of the market, from technology (XLK) to utilities (XLU). Always tracked.";
        public const string OwnExplain = "A list of your own.";

        public const string NeedsAList = "A scanner needs at least one list to run over.";
        public const string NoSuchList = "That list isn't one of yours.";
        public const string NameNeeded = "Give the list a name, 60 characters at most.";
        public const string NameTaken = "You already have a list with that name.";
        public const string TooManyLists = "You have 10 lists, which is the most. Delete one first.";
        public const string ListFull = "A list holds 100 at most. Take one off to add another.";
        public const string BadSymbol = "A symbol is 1 to 12 letters, numbers, dots or dashes, such as AAPL or BRK.B.";
        public const string AlreadyWeekly = "This rule already has the weekly test.";
        public const string WeeklyName = ", weekly agrees";

        public static string OverTheCap(int max) =>
            $"Your scanners check {max} stocks and funds at most, counting what you hold, watch and list. Take one off a list to add another.";

        public static string History(int needed) =>
            $"A scanner needs a stock's bars before it can judge it: {needed} market days for the longest look-back. A stock added today has its two years "
            + "of bars within about ten minutes of the next run; one that only started trading lately is skipped by the scanners that look further back than it has.";
    }

    /// <param name="Bars">Daily bars saved for it</param>
    public record ListSymbolModel(string Symbol, string Name, string Kind, int Bars);

    /// <param name="Key">What a scanner names it by: "holdings", "watch", "sectors" or "list-12"</param>
    /// <param name="ListId">Set for one of the person's own, which can be renamed, added to and deleted</param>
    /// <param name="Symbols">Listed for the person's own lists; the others are shown where they are kept</param>
    public record ScanListRowModel(string Key, int? ListId, string Name, string Explain, int Count, IReadOnlyList<ListSymbolModel> Symbols);

    /// <param name="Lists">The keys of the lists it runs over</param>
    public record ScannerListsModel(string Key, int Number, string Name, string Direction, bool On, bool Custom, IReadOnlyList<string> Lists);

    /// <param name="Symbols">How many different stocks and funds the person holds, watches and lists</param>
    /// <param name="ShortHistory">Those with fewer saved bars than the longest look-back needs</param>
    public record ScanSettingsModel(bool Available, IReadOnlyList<ScannerListsModel> Scanners, IReadOnlyList<ScanListRowModel> Lists, int Symbols, int MaxSymbols,
        int MaxLists, int MaxListSymbols, int MaxListName, IReadOnlyList<ListSymbolModel> ShortHistory, string HistoryNote, string Notice, ScanAiModel? Ai = null);

    /// <summary>The scanners' AI on the settings page: the person's switch and the month's money, which briefings share</summary>
    /// <param name="HostOn">False when reading is turned off for the whole site: the switch is shown, and says so</param>
    /// <param name="Reading">The person's own switch</param>
    /// <param name="Spent">Dollars spent on AI this month, briefings included</param>
    /// <param name="Held">Dollars held back for batches still out</param>
    /// <param name="Limit">The person's monthly limit, set on the briefing settings page</param>
    /// <param name="LastNight">What came of the newest night's reading, in a sentence; null before the first</param>
    public record ScanAiModel(bool HostOn, bool Reading, decimal Spent, decimal Held, decimal Limit, string Explain, string? HostNote, string? LastNight);

    public class ScanSettingsPages(ElysianContext context, ScannerPages pages, ScanStocks stocks, IMarketBars market, TimeProvider clock, ScanReader reader)
    {
        /// <summary>The most bars any rule can ask for: a 252-bar look-back and the bar before it</summary>
        public const int FullHistory = ScanRuleFormat.MaxLookBack + 1;

        public async Task<ScanSettingsModel> ModelAsync(CancellationToken cancellationToken)
        {
            if (!pages.Available) return new(false, [], [], 0, pages.MaxSymbols, ScanList.MaxPerPerson, ScanList.MaxSymbols, ScanList.NameLength, [], "", ScannerWords.Notice);
            // First, while nothing else is being read: a page's requests share one connection
            var ai = await AiAsync(cancellationToken);
            var userId = pages.UserId;
            var lists = await stocks.ListsAsync(userId, cancellationToken);
            var mine = lists.Mine();
            var today = MarketTime.NewYorkDate(clock.GetUtcNow());
            var counts = await market.CountAsync([.. mine], today.AddDays(-ScanService.HistoryDays), cancellationToken);

            var models = new List<ScanListRowModel>
            {
                new(Scanner.Holdings, null, ListWords.Holdings, ListWords.HoldingsExplain, lists.Held.Count, []),
                new(Scanner.Watch, null, ListWords.Watch, ListWords.WatchExplain, lists.Watching.Count, []),
                new(Scanner.Sectors, null, ListWords.Sectors, ListWords.SectorsExplain, StockLists.SectorFundSymbols.Count, []),
            };
            models.AddRange(lists.Own.Select(l => new ScanListRowModel(Scanner.ListKey(l.ScanListId), l.ScanListId, l.Name, ListWords.OwnExplain, l.Symbols.Count,
                [.. l.Symbols.Select(s => new ListSymbolModel(s.Symbol, s.Name, s.Kind, counts.GetValueOrDefault(s.Symbol)))])));

            var known = lists.Keys().ToHashSet(StringComparer.Ordinal);
            var rows = await context.Scanners.AsNoTracking().Where(s => s.UserId == userId).ToListAsync(cancellationToken);
            var scanners = (await pages.ScannersAsync(cancellationToken)).Select(s =>
            {
                var row = s.ScannerId is int id ? rows.FirstOrDefault(r => r.ScannerId == id) : null;
                var chosen = row?.Lists ?? ReadyMadeScanners.Find(s.Key)?.Lists ?? Scanner.AllLists;
                return new ScannerListsModel(s.Key, s.Number, s.Name, s.Direction, s.On, s.Custom,
                    [.. chosen.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(known.Contains)]);
            }).ToList();

            // By name only where the person put it on a list or the watch list; a holding is shown by its symbol
            var names = lists.Own.SelectMany(l => l.Symbols).GroupBy(s => s.Symbol, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var few = mine.Where(s => counts.GetValueOrDefault(s) < FullHistory)
                .Select(s => new ListSymbolModel(s, names.GetValueOrDefault(s)?.Name ?? "", names.GetValueOrDefault(s)?.Kind ?? "", counts.GetValueOrDefault(s))).ToList();
            return new(true, scanners, models, mine.Count, pages.MaxSymbols, ScanList.MaxPerPerson, ScanList.MaxSymbols, ScanList.NameLength, few,
                ListWords.History(FullHistory), ScannerWords.Notice, ai);
        }

        public async Task<ScanAiModel> AiAsync(CancellationToken cancellationToken)
        {
            var userId = pages.UserId;
            var budget = await reader.BudgetAsync(userId, cancellationToken);
            var last = await context.ScanReadings.AsNoTracking().Where(r => r.UserId == userId && r.Kind == ScanReading.Night)
                .OrderByDescending(r => r.Day).FirstOrDefaultAsync(cancellationToken);
            return new ScanAiModel(reader.HostOn, await reader.PersonOnAsync(userId, cancellationToken), Math.Round(budget.Spent, 2), Math.Round(budget.Held, 2),
                budget.Limit, ReadingWords.Explain, reader.HostOn ? null : ReadingWords.HostOff, last == null ? null : ReadingWords.Last(last));
        }

        public async Task<ScanList> OwnAsync(int listId, CancellationToken cancellationToken) =>
            await context.ScanLists.FirstOrDefaultAsync(l => l.ScanListId == listId && l.UserId == pages.UserId, cancellationToken)
                ?? throw new NotFoundException();
    }

    /// <summary>The scanner settings page: each scanner's lists, the lists themselves, and how many stocks they come to against the limit</summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetScanSettingsQuery : IRequest<ScanSettingsModel>;

    public class GetScanSettingsQueryHandler(ScanSettingsPages settings) : IRequestHandler<GetScanSettingsQuery, ScanSettingsModel>
    {
        public Task<ScanSettingsModel> Handle(GetScanSettingsQuery request, CancellationToken cancellationToken) => settings.ModelAsync(cancellationToken);
    }

    /// <summary>
    /// Turns the assistant's overnight reading on or off for the person, from the next night on. Off stops new batches;
    /// one already sent is still collected, since it is paid for either way.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record SaveScanReadingCommand(bool On) : IRequest<ScanSettingsModel>;

    public class SaveScanReadingCommandHandler(ElysianContext context, ScannerPages pages, ScanSettingsPages settings, TimeProvider clock)
        : IRequestHandler<SaveScanReadingCommand, ScanSettingsModel>
    {
        public async Task<ScanSettingsModel> Handle(SaveScanReadingCommand request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var userId = pages.UserId;
            var row = await context.ScanSettings.FirstOrDefaultAsync(s => s.UserId == userId, cancellationToken);
            if (row == null)
            {
                row = new ScanSettings { UserId = userId };
                context.ScanSettings.Add(row);
            }
            if (row.Reading != request.On || row.ScanSettingsId == 0)
            {
                row.Reading = request.On;
                row.UpdatedAt = clock.GetUtcNow();
                await context.SaveChangesAsync(cancellationToken);
            }
            return await settings.ModelAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Sets which lists a scanner runs over, from its next night on. The rule isn't touched, so this isn't a new
    /// version: the signals it found on the lists it had stay in its record.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record SaveScannerListsCommand(string Key, List<string> Lists) : IRequest<ScanSettingsModel>;

    public class SaveScannerListsCommandHandler(ElysianContext context, ScannerPages pages, ScanStocks stocks, ScanSettingsPages settings, TimeProvider clock)
        : IRequestHandler<SaveScannerListsCommand, ScanSettingsModel>
    {
        public async Task<ScanSettingsModel> Handle(SaveScannerListsCommand request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var userId = pages.UserId;
            var lists = await stocks.ListsAsync(userId, cancellationToken);
            var known = lists.Keys().ToList();
            var asked = (request.Lists ?? []).Select(l => (l ?? "").Trim()).Where(l => l.Length > 0).Distinct(StringComparer.Ordinal).ToList();
            if (asked.Count == 0) throw new CustomValidationException([new ValidationFailure("Lists", ListWords.NeedsAList)]);
            if (asked.Any(l => !known.Contains(l, StringComparer.Ordinal))) throw new CustomValidationException([new ValidationFailure("Lists", ListWords.NoSuchList)]);
            // Kept in the page's order, so the same choice is always the same text
            var chosen = string.Join(',', known.Where(asked.Contains));
            var now = clock.GetUtcNow();

            Scanner? scanner;
            if (ScannerKeys.OwnId(request.Key) is int ownId)
            {
                scanner = await context.Scanners.FirstOrDefaultAsync(s => s.ScannerId == ownId && s.UserId == userId && s.Key == null && s.ArchivedAt == null,
                    cancellationToken) ?? throw new NotFoundException();
            }
            else
            {
                var made = ReadyMadeScanners.Find(request.Key) ?? throw new NotFoundException();
                scanner = await context.Scanners.FirstOrDefaultAsync(s => s.UserId == userId && s.Key == made.Key, cancellationToken);
                if (scanner == null)
                {
                    // Not turned on yet: its row is made, off, so the choice is kept for when it is
                    scanner = new Scanner { UserId = userId, Key = made.Key, Name = made.Name, IsOn = false, Lists = chosen, CreatedAt = now, UpdatedAt = now };
                    context.Scanners.Add(scanner);
                }
            }
            if (scanner.Lists != chosen)
            {
                scanner.Lists = chosen;
                scanner.UpdatedAt = now;
            }
            await context.SaveChangesAsync(cancellationToken);
            return await settings.ModelAsync(cancellationToken);
        }
    }

    /// <summary>Makes one of the person's own lists, or renames one</summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record SaveScanListCommand(int? ListId, string Name) : IRequest<ScanSettingsModel>;

    public class SaveScanListCommandHandler(ElysianContext context, ScannerPages pages, ScanSettingsPages settings, TimeProvider clock)
        : IRequestHandler<SaveScanListCommand, ScanSettingsModel>
    {
        public async Task<ScanSettingsModel> Handle(SaveScanListCommand request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var userId = pages.UserId;
            var name = (request.Name ?? "").Trim();
            if (name.Length == 0 || name.Length > ScanList.NameLength || name.Any(char.IsControl))
            {
                throw new CustomValidationException([new ValidationFailure("Name", ListWords.NameNeeded)]);
            }
            var mine = await context.ScanLists.Where(l => l.UserId == userId).ToListAsync(cancellationToken);
            if (mine.Any(l => l.ScanListId != request.ListId && string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new CustomValidationException([new ValidationFailure("Name", ListWords.NameTaken)]);
            }
            var now = clock.GetUtcNow();
            if (request.ListId is int id)
            {
                var list = mine.FirstOrDefault(l => l.ScanListId == id) ?? throw new NotFoundException();
                list.Name = name;
                list.UpdatedAt = now;
            }
            else
            {
                if (mine.Count >= ScanList.MaxPerPerson) throw new ConflictException(ListWords.TooManyLists);
                context.ScanLists.Add(new ScanList { UserId = userId, Name = name, CreatedAt = now, UpdatedAt = now });
            }
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Made twice at once from two tabs: the unique index kept one
                throw new CustomValidationException([new ValidationFailure("Name", ListWords.NameTaken)]);
            }
            return await settings.ModelAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Deletes one of the person's own lists. A scanner that ran over it stops running over it; one that ran over
    /// nothing else goes back to what the person holds and watches. No signal is touched.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record DeleteScanListCommand(int ListId) : IRequest<ScanSettingsModel>;

    public class DeleteScanListCommandHandler(ElysianContext context, ScannerPages pages, ScanSettingsPages settings, TimeProvider clock)
        : IRequestHandler<DeleteScanListCommand, ScanSettingsModel>
    {
        public async Task<ScanSettingsModel> Handle(DeleteScanListCommand request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var userId = pages.UserId;
            var list = await settings.OwnAsync(request.ListId, cancellationToken);
            var key = Scanner.ListKey(list.ScanListId);
            var now = clock.GetUtcNow();
            foreach (var scanner in await context.Scanners.Where(s => s.UserId == userId).ToListAsync(cancellationToken))
            {
                var keys = scanner.Lists.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (!keys.Contains(key, StringComparer.Ordinal)) continue;
                var left = keys.Where(k => k != key).ToList();
                scanner.Lists = left.Count > 0 ? string.Join(',', left) : ReadyMadeScanners.Find(scanner.Key)?.Lists ?? Scanner.AllLists;
                scanner.UpdatedAt = now;
            }
            context.ScanListSymbols.RemoveRange(await context.ScanListSymbols.Where(s => s.UserId == userId && s.ScanListId == list.ScanListId).ToListAsync(cancellationToken));
            context.ScanLists.Remove(list);
            await context.SaveChangesAsync(cancellationToken);
            return await settings.ModelAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Puts a US stock or fund on one of the person's own lists. It must be one the market data provider knows. Its
    /// bars are fetched by the next run of the history job, and scanners judge it once it has enough.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record AddScanListSymbolCommand(int ListId, string Symbol) : IRequest<ScanSettingsModel>;

    public class AddScanListSymbolCommandHandler(ElysianContext context, ScannerPages pages, ScanStocks stocks, ScanSettingsPages settings, IMarketData market,
        TimeProvider clock) : IRequestHandler<AddScanListSymbolCommand, ScanSettingsModel>
    {
        public async Task<ScanSettingsModel> Handle(AddScanListSymbolCommand request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var userId = pages.UserId;
            var typed = request.Symbol?.Trim().ToUpperInvariant();
            if (!InvestmentMath.IsSymbol(typed)) throw new CustomValidationException([new ValidationFailure("Symbol", ListWords.BadSymbol)]);
            var symbol = InvestmentMath.Normalize(typed!);
            var list = await settings.OwnAsync(request.ListId, cancellationToken);

            var on = await context.ScanListSymbols.Where(s => s.UserId == userId && s.ScanListId == list.ScanListId).Select(s => s.Symbol).ToListAsync(cancellationToken);
            if (on.Contains(symbol)) throw new CustomValidationException([new ValidationFailure("Symbol", $"{symbol} is already on this list.")]);
            if (on.Count >= ScanList.MaxSymbols) throw new ConflictException(ListWords.ListFull);
            var mine = (await stocks.ListsAsync(userId, cancellationToken)).Mine();
            if (!mine.Contains(symbol) && mine.Count >= pages.MaxSymbols) throw new ConflictException(ListWords.OverTheCap(pages.MaxSymbols));

            // Usually answered from the search the page just made, so it costs no call
            var search = await market.SearchAsync(symbol, cancellationToken);
            if (search.RetryAfter is TimeSpan wait)
            {
                throw new TooManyRequestsException("Finnhub's limit is reached for the moment. Try again in a few seconds.", clock.GetUtcNow() + wait);
            }
            if (search.ProviderFailed) throw new ConflictException("Finnhub isn't answering right now. Try again in a minute.");
            var match = search.Matches.FirstOrDefault(m => m.Symbol == symbol)
                ?? throw new CustomValidationException([new ValidationFailure("Symbol", $"Finnhub doesn't have {symbol} as a US stock or fund.")]);

            var now = clock.GetUtcNow();
            context.ScanListSymbols.Add(new ScanListSymbol
            {
                UserId = userId, ScanListId = list.ScanListId, Symbol = symbol, Name = match.Name.Length > 200 ? match.Name[..200] : match.Name, Kind = match.Kind,
                AddedAt = now,
            });
            list.UpdatedAt = now;
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Added twice at once from two taps or two tabs: the unique index kept one
                throw new CustomValidationException([new ValidationFailure("Symbol", $"{symbol} is already on this list.")]);
            }
            return await settings.ModelAsync(cancellationToken);
        }
    }

    /// <summary>Takes a symbol off one of the person's own lists. Taking off one that isn't there is fine. Its signals stay and are still followed.</summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record RemoveScanListSymbolCommand(int ListId, string Symbol) : IRequest<ScanSettingsModel>;

    public class RemoveScanListSymbolCommandHandler(ElysianContext context, ScannerPages pages, ScanSettingsPages settings, TimeProvider clock)
        : IRequestHandler<RemoveScanListSymbolCommand, ScanSettingsModel>
    {
        public async Task<ScanSettingsModel> Handle(RemoveScanListSymbolCommand request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var userId = pages.UserId;
            var list = await settings.OwnAsync(request.ListId, cancellationToken);
            var symbol = InvestmentMath.Normalize(request.Symbol ?? "");
            var row = await context.ScanListSymbols.FirstOrDefaultAsync(s => s.UserId == userId && s.ScanListId == list.ScanListId && s.Symbol == symbol, cancellationToken);
            if (row != null)
            {
                context.ScanListSymbols.Remove(row);
                list.UpdatedAt = clock.GetUtcNow();
                await context.SaveChangesAsync(cancellationToken);
            }
            return await settings.ModelAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Makes a copy of a scanner that also asks the weekly trend to agree, as one of the person's own, off until they
    /// turn it on. The two then run side by side, each with its own record, so the record shows whether the weekly
    /// test helped. It isn't assumed to.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record CopyWithWeeklyCommand(string Key) : IRequest<ScannerPageModel>;

    public class CopyWithWeeklyCommandHandler(ElysianContext context, ScannerPages pages, ISender sender) : IRequestHandler<CopyWithWeeklyCommand, ScannerPageModel>
    {
        public async Task<ScannerPageModel> Handle(CopyWithWeeklyCommand request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var userId = pages.UserId;
            Scanner? source;
            string? json;
            if (ScannerKeys.OwnId(request.Key) is int ownId)
            {
                source = await context.Scanners.AsNoTracking().FirstOrDefaultAsync(s => s.ScannerId == ownId && s.UserId == userId && s.Key == null, cancellationToken)
                    ?? throw new NotFoundException();
                json = null;
            }
            else
            {
                var made = ReadyMadeScanners.Find(request.Key) ?? throw new NotFoundException();
                source = await context.Scanners.AsNoTracking().FirstOrDefaultAsync(s => s.UserId == userId && s.Key == made.Key, cancellationToken);
                json = made.RuleJson;
            }
            // The rule as the person has it, when they have it
            if (source != null)
            {
                json = await context.ScannerVersions.AsNoTracking().Where(v => v.UserId == userId && v.ScannerId == source.ScannerId)
                    .OrderByDescending(v => v.Version).Select(v => v.RuleJson).FirstOrDefaultAsync(cancellationToken) ?? json;
            }
            if (json == null || ScanRuleFormat.Parse(json, out _) is not ScanRule rule) throw new NotFoundException();
            if (rule.WeeklyAgrees) throw new ConflictException(ListWords.AlreadyWeekly);

            var copy = JsonNode.Parse(json)!.AsObject();
            var room = 80 - ListWords.WeeklyName.Length;
            copy["name"] = (rule.Name.Length > room ? rule.Name[..room].TrimEnd() : rule.Name) + ListWords.WeeklyName;
            copy["weekly_agrees"] = true;
            var page = await sender.Send(new SaveScannerCommand(null, copy.ToJsonString()), cancellationToken);

            // It runs over the same lists as the one it was copied from
            var lists = source?.Lists ?? ReadyMadeScanners.Find(request.Key)?.Lists ?? Scanner.AllLists;
            if (page.Scanner.ScannerId is int newId && lists != Scanner.AllLists)
            {
                var made = await context.Scanners.FirstAsync(s => s.ScannerId == newId && s.UserId == userId, cancellationToken);
                made.Lists = lists;
                await context.SaveChangesAsync(cancellationToken);
            }
            return page;
        }
    }
}
