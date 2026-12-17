using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.CongressTrades;
using Elysian.Application.Features.CongressTrades.Commands;
using Elysian.Application.Features.Investments;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Briefings.Queries
{
    /// <summary>
    /// Votes on passage of a bill a company's own lobbying report named (robsmitha.com docs/market-briefings-review.md,
    /// row 36): the company's lobbying client as this site approved it on the Congress page, its LDA reports of the last
    /// four quarters, each bill they name whose number matches the title written beside it, and the House and Senate
    /// votes on passage of that bill in the days asked. Facts only: the line never says the lobbying and the vote are
    /// connected beyond the report naming the bill.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetLobbyingVotesQuery(IReadOnlyCollection<string> Symbols, DateOnly From, DateOnly To) : IRequest<List<LobbyingVoteModel>>;

    public class GetLobbyingVotesQueryHandler(ElysianContext context) : IRequestHandler<GetLobbyingVotesQuery, List<LobbyingVoteModel>>
    {
        /// <summary>How far back a report can be and still count: a year of quarters</summary>
        public const int ReportDays = 400;

        public async Task<List<LobbyingVoteModel>> Handle(GetLobbyingVotesQuery request, CancellationToken cancellationToken)
        {
            var symbols = request.Symbols.Select(InvestmentMath.Normalize).Distinct().ToList();
            if (symbols.Count == 0) return [];
            var clients = await context.LobbyingClientMatches.AsNoTracking()
                .Where(m => symbols.Contains(m.Ticker) && m.Status == LobbyingClientMatch.Approved && m.ClientKey != "")
                .Select(m => new { m.Ticker, m.ClientKey }).ToListAsync(cancellationToken);
            if (clients.Count == 0) return [];

            var keys = clients.Select(c => c.ClientKey).Distinct().ToList();
            var fromYear = request.From.AddDays(-ReportDays).Year;
            var reports = await context.LobbyingReports.AsNoTracking().Include(r => r.Bills)
                .Where(r => keys.Contains(r.ClientKey) && r.Year >= fromYear).ToListAsync(cancellationToken);
            var oldest = request.From.AddDays(-ReportDays);
            reports = [.. reports.Where(r => QuarterEnd(r.Year, r.Period) >= oldest)];
            var named = reports.SelectMany(r => r.Bills.Where(b => b.Check == LobbyingReportBill.Matches).Select(b => (Report: r, Bill: b))).ToList();
            if (named.Count == 0) return [];

            var congresses = named.Select(n => n.Bill.Congress).Distinct().ToList();
            var votes = await context.CongressVotes.AsNoTracking()
                .Where(v => v.BillType != null && v.BillNumber != null && congresses.Contains(v.Congress) && v.Date >= request.From && v.Date <= request.To)
                .ToListAsync(cancellationToken);

            var found = new List<LobbyingVoteModel>();
            foreach (var vote in votes.Where(v => IsPassage(v.Question)).OrderBy(v => v.Date).ThenBy(v => v.CongressVoteId))
            {
                foreach (var client in clients)
                {
                    // The newest of the client's reports that names the bill
                    var report = named.Where(n => n.Report.ClientKey == client.ClientKey && n.Bill.Congress == vote.Congress
                            && n.Bill.Type == vote.BillType && n.Bill.Number == vote.BillNumber)
                        .Select(n => n.Report).OrderByDescending(r => QuarterEnd(r.Year, r.Period)).FirstOrDefault();
                    if (report == null) continue;
                    found.Add(new LobbyingVoteModel(client.Ticker, report.ClientName, SaveLobbyingCommandHandler.QuarterLabel(report.Year, report.Period),
                        BillNumbers.Label(vote.BillType!, vote.BillNumber!.Value), vote.Chamber, vote.Date, vote.Question, vote.Result, vote.Yes, vote.No,
                        vote.Url, report.DocumentUrl, vote.CongressVoteId));
                }
            }
            return found;
        }

        /// <summary>A vote on passing the bill or resolution itself, not on a motion, an amendment or a rule</summary>
        public static bool IsPassage(string question) =>
            question.Contains("Passage", StringComparison.OrdinalIgnoreCase)
            || question.Contains("Suspend the Rules and Pass", StringComparison.OrdinalIgnoreCase)
            || question.StartsWith("On the Joint Resolution", StringComparison.OrdinalIgnoreCase)
            || question.StartsWith("On the Concurrent Resolution", StringComparison.OrdinalIgnoreCase)
            || question.StartsWith("On Agreeing to the Resolution", StringComparison.OrdinalIgnoreCase);

        private static DateOnly QuarterEnd(int year, string period) => period switch
        {
            "first_quarter" => new DateOnly(year, 3, 31),
            "second_quarter" => new DateOnly(year, 6, 30),
            "third_quarter" => new DateOnly(year, 9, 30),
            _ => new DateOnly(year, 12, 31),
        };
    }
}
