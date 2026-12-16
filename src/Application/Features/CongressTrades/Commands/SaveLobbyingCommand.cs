using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.CongressTrades.Commands
{
    /// <summary>
    /// Lobbying (robsmitha.com docs/congress-trades-plan.md, Phase 5), in two parts:
    /// - Suggestions: for each stock the site holds or watches, and the 25 most traded by members over 90 days,
    ///   the LDA client names that are the company, waiting for the person to approve or reject (answer 3).
    /// - Reports: for each approved client, the quarterly reports covering the site's trades, with the bills each
    ///   names read out of its text and checked against their titles.
    /// Both within a per-run budget of calls; the next run carries on.
    /// </summary>
    public record SaveLobbyingCommand : IRequest<string>;

    public class SaveLobbyingCommandHandler(ElysianContext context, PlatformContext platform, ILobbyingSource lda, ICongressGov congressGov,
        IMarketData market, TimeProvider clock, MarketJobPacing pacing, ILogger<SaveLobbyingCommandHandler> logger) : IRequestHandler<SaveLobbyingCommand, string>
    {
        public const int MostTraded = 25;
        public const int LdaCallsPerRun = 40;
        public const int BillCallsPerRun = 80;

        /// <summary>A ticker whose search found nothing is searched again after this</summary>
        public static readonly TimeSpan SearchAgain = TimeSpan.FromDays(30);

        /// <summary>A quarter still taking amendments is read again after this; older ones are read once</summary>
        public static readonly TimeSpan RecentQuarterAgain = TimeSpan.FromDays(7);

        /// <summary>LDA is asked once a second</summary>
        public static readonly TimeSpan Pause = TimeSpan.FromSeconds(1);

        /// <summary>Reports are due 20 days after a quarter ends</summary>
        public const int DeadlineDays = 20;

        public async Task<string> Handle(SaveLobbyingCommand request, CancellationToken cancellationToken)
        {
            var now = clock.GetUtcNow();
            var today = DateOnly.FromDateTime(now.UtcDateTime);
            var budget = new Budget();

            var suggested = await SuggestAsync(today, now, budget, cancellationToken);
            var (reports, quarters, bills) = await ReportsAsync(today, now, budget, cancellationToken);

            var run = await CongressSources.RunAsync(platform, CongressSources.Lobbying, cancellationToken);
            if (budget.Failed) CongressSources.Record(run, CongressSourceOutcome.Failed, now);
            else if (budget.Lda < LdaCallsPerRun) CongressSources.Record(run, CongressSourceOutcome.Ok, now);
            else
            {
                run.LastTriedAt = now;
                run.Outcome = "partial";
            }
            await platform.SaveChangesAsync(cancellationToken);

            var line = $"{suggested} clients suggested, {reports} reports in {quarters} quarters, {bills} bills checked, {budget.Lda} LDA calls"
                + (budget.Failed ? "; LDA failed" : "");
            logger.LogInformation("Lobbying: {Line}", line);
            return line;
        }

        private sealed class Budget
        {
            public int Lda;
            public int Bills;
            public bool Failed;
        }

        private async Task<int> SuggestAsync(DateOnly today, DateTimeOffset now, Budget budget, CancellationToken cancellationToken)
        {
            var (_, held) = await HoldingLots.TenantSymbolsAsync(context, cancellationToken);
            var since = today.AddDays(-90);
            var traded = (await context.CongressTrades.AsNoTracking().Where(t => t.TransactionDate >= since)
                    .Select(t => new { t.Ticker, Member = t.Bioguide ?? t.MemberSlug }).ToListAsync(cancellationToken))
                .GroupBy(t => t.Ticker).OrderByDescending(g => g.Select(t => t.Member).Distinct().Count()).ThenBy(g => g.Key)
                .Take(MostTraded).Select(g => g.Key);
            var tickers = held.Concat(traded).Distinct(StringComparer.Ordinal).ToList();
            if (tickers.Count == 0) return 0;

            var matches = await context.LobbyingClientMatches.ToListAsync(cancellationToken);
            // Never searched, or searched and nothing found a while ago; a ticker with clients is settled until the person decides
            var byTicker = matches.GroupBy(m => m.Ticker).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            var due = tickers.Where(t => !byTicker.TryGetValue(t, out var rows)
                || rows.All(r => r.ClientKey == "") && now - rows.Max(r => r.UpdatedAt) > SearchAgain).ToList();
            if (due.Count == 0) return 0;

            var profiles = await market.GetProfilesAsync(due, MarketCaller.Job, cancellationToken);
            var added = 0;
            foreach (var ticker in due)
            {
                if (budget.Lda >= LdaCallsPerRun || budget.Failed) break;
                if (!profiles.Values.TryGetValue(ticker, out var profile) || string.IsNullOrWhiteSpace(profile.Name)) continue;

                var term = LobbyingNames.SearchTerm(profile.Name);
                if (term.Length < 2) continue;
                if (budget.Lda > 0) await pacing.WaitAsync(Pause, cancellationToken);
                var found = await lda.SearchClientsAsync(term, cancellationToken);
                budget.Lda++;
                if (found.Outcome != CongressSourceOutcome.Ok)
                {
                    budget.Failed = true;
                    break;
                }

                var groups = found.Value!.Where(c => LobbyingNames.IsCompany(c.Name, profile.Name))
                    .GroupBy(c => LobbyingNames.Key(c.Name)).ToList();
                // A marker row (no client) so the ticker isn't searched again before SearchAgain
                var marker = matches.FirstOrDefault(m => m.Ticker == ticker && m.ClientKey == "");
                if (groups.Count == 0)
                {
                    if (marker == null)
                    {
                        marker = new LobbyingClientMatch { Ticker = ticker, Company = Clip(profile.Name, 200), ClientKey = "", ClientName = "", Status = LobbyingClientMatch.Suggested };
                        context.LobbyingClientMatches.Add(marker);
                        matches.Add(marker);
                    }
                    marker.UpdatedAt = now;
                    continue;
                }
                if (marker != null) context.LobbyingClientMatches.Remove(marker);

                foreach (var group in groups)
                {
                    var existing = matches.FirstOrDefault(m => m.Ticker == ticker && m.ClientKey == group.Key);
                    if (existing != null)
                    {
                        existing.Records = group.Count();
                        existing.UpdatedAt = now;
                        continue;
                    }
                    context.LobbyingClientMatches.Add(new LobbyingClientMatch
                    {
                        Ticker = ticker,
                        Company = Clip(profile.Name, 200),
                        ClientKey = Clip(group.Key, 300),
                        ClientName = Clip(group.OrderByDescending(c => c.Name.Length).First().Name, 300),
                        Records = group.Count(),
                        Status = LobbyingClientMatch.Suggested,
                        UpdatedAt = now,
                    });
                    added++;
                }
            }
            await context.SaveChangesAsync(cancellationToken);
            return added;
        }

        private async Task<(int Reports, int Quarters, int Bills)> ReportsAsync(DateOnly today, DateTimeOffset now, Budget budget, CancellationToken cancellationToken)
        {
            var approved = await context.LobbyingClientMatches.AsNoTracking()
                .Where(m => m.Status == LobbyingClientMatch.Approved && m.ClientKey != "")
                .Select(m => new { m.ClientKey, m.Company })
                .ToListAsync(cancellationToken);
            if (approved.Count == 0) return (0, 0, 0);

            var oldestTrade = await context.CongressTrades.AsNoTracking().OrderBy(t => t.TransactionDate).Select(t => (DateOnly?)t.TransactionDate)
                .FirstOrDefaultAsync(cancellationToken) ?? today;
            var quarters = Quarters(oldestTrade.AddDays(-90), today);
            var reports = 0;
            var quartersRead = 0;
            var bills = 0;

            foreach (var client in approved.DistinctBy(a => a.ClientKey))
            {
                var fetched = await platform.LobbyingFetches.Where(f => f.ClientKey == client.ClientKey).ToListAsync(cancellationToken);
                // Newest first: the newest quarters matter most and take amendments
                foreach (var (year, period, ends) in quarters.OrderByDescending(q => q.Ends))
                {
                    if (budget.Lda >= LdaCallsPerRun || budget.Failed) return (reports, quartersRead, bills);
                    var done = fetched.FirstOrDefault(f => f.Year == year && f.Period == period);
                    var recent = today < ends.AddDays(DeadlineDays + 120);
                    if (done != null && (!recent || now - done.FetchedAt < RecentQuarterAgain)) continue;

                    if (budget.Lda > 0) await pacing.WaitAsync(Pause, cancellationToken);
                    var filings = await lda.GetFilingsAsync(LobbyingNames.SearchTerm(client.Company), year, period, cancellationToken);
                    budget.Lda++;
                    if (filings.Outcome != CongressSourceOutcome.Ok)
                    {
                        budget.Failed = true;
                        return (reports, quartersRead, bills);
                    }

                    var mine = filings.Value!.Where(f => LobbyingNames.Key(f.ClientName) == client.ClientKey && !f.FilingType.StartsWith('R')).ToList();
                    foreach (var filing in mine)
                    {
                        bills += await SaveReportAsync(filing, client.ClientKey, now, budget, cancellationToken);
                        reports++;
                    }
                    if (done == null)
                    {
                        done = new LobbyingFetch { ClientKey = client.ClientKey, Year = year, Period = period };
                        platform.LobbyingFetches.Add(done);
                    }
                    done.Reports = mine.Count;
                    done.FetchedAt = now;
                    await platform.SaveChangesAsync(cancellationToken);
                    quartersRead++;
                }
            }
            return (reports, quartersRead, bills);
        }

        /// <summary>Saves a report and the bills it names, each checked against its title; returns the bills checked</summary>
        private async Task<int> SaveReportAsync(LobbyingFiling filing, string clientKey, DateTimeOffset now, Budget budget, CancellationToken cancellationToken)
        {
            var congress = CongressCalendar.ForQuarter(filing.Year, filing.Period);
            var found = filing.Descriptions.SelectMany(BillNumbers.Find).ToList();
            var bills = new List<LobbyingReportBill>();
            foreach (var bill in found.GroupBy(f => (f.Type, f.Number)))
            {
                if (budget.Bills < BillCallsPerRun)
                {
                    budget.Bills += await CongressBills.EnsureAsync(platform, congressGov, congress, bill.Key.Type, bill.Key.Number, now, cancellationToken);
                }
                var actual = await platform.CongressBills.AsNoTracking()
                    .FirstOrDefaultAsync(b => b.Congress == congress && b.Type == bill.Key.Type && b.Number == bill.Key.Number, cancellationToken);
                // Every place the report names it: one title that fits is enough
                var checks = bill.Select(f => actual == null ? LobbyingReportBill.NoTitle
                    : !actual.Found ? LobbyingReportBill.NotFound
                    : BillNumbers.Check(f.Beside, actual.Title)).ToList();
                var check = checks.Contains(LobbyingReportBill.Matches) ? LobbyingReportBill.Matches
                    : checks.Contains(LobbyingReportBill.TitleDisagrees) ? LobbyingReportBill.TitleDisagrees
                    : checks.Contains(LobbyingReportBill.NotFound) ? LobbyingReportBill.NotFound
                    : LobbyingReportBill.NoTitle;
                var first = bill.First();
                bills.Add(new LobbyingReportBill
                {
                    FilingUuid = filing.FilingUuid,
                    Written = Clip(first.Written, 40),
                    TitleWritten = string.IsNullOrWhiteSpace(first.Beside) ? null : Clip(first.Beside, 300),
                    Congress = congress,
                    Type = bill.Key.Type,
                    Number = bill.Key.Number,
                    Check = check,
                });
            }

            var report = await platform.LobbyingReports.Include(r => r.Bills).FirstOrDefaultAsync(r => r.FilingUuid == filing.FilingUuid, cancellationToken);
            if (report == null)
            {
                report = new LobbyingReport { FilingUuid = filing.FilingUuid };
                platform.LobbyingReports.Add(report);
            }
            else
            {
                platform.LobbyingReportBills.RemoveRange(report.Bills);
            }
            report.ClientId = filing.ClientId;
            report.ClientName = Clip(filing.ClientName, 300);
            report.ClientKey = clientKey;
            report.Registrant = filing.Registrant == null ? null : Clip(filing.Registrant, 300);
            report.Year = filing.Year;
            report.Period = Clip(filing.Period, 32);
            report.FilingType = Clip(filing.FilingType, 16);
            report.DocumentUrl = filing.DocumentUrl == null ? null : Clip(filing.DocumentUrl, 400);
            report.Income = filing.Income;
            report.Expenses = filing.Expenses;
            report.PostedAt = filing.PostedAt;
            report.FetchedAt = now;
            report.BillsNamed = bills.Count;
            report.Bills = bills;
            await platform.SaveChangesAsync(cancellationToken);
            return bills.Count;
        }

        /// <summary>The quarters from <paramref name="from"/> to <paramref name="today"/> whose reports are due</summary>
        public static List<(int Year, string Period, DateOnly Ends)> Quarters(DateOnly from, DateOnly today)
        {
            var quarters = new List<(int, string, DateOnly)>();
            var start = new DateOnly(from.Year, (from.Month - 1) / 3 * 3 + 1, 1);
            for (var q = start; q <= today; q = q.AddMonths(3))
            {
                var ends = q.AddMonths(3).AddDays(-1);
                if (today < ends.AddDays(DeadlineDays)) break;
                quarters.Add((q.Year, Period(q.Month), ends));
            }
            return quarters;
        }

        public static string Period(int month) => ((month - 1) / 3) switch
        {
            0 => "first_quarter",
            1 => "second_quarter",
            2 => "third_quarter",
            _ => "fourth_quarter",
        };

        public static string QuarterLabel(int year, string period) => period switch
        {
            "first_quarter" => $"Q1 {year}",
            "second_quarter" => $"Q2 {year}",
            "third_quarter" => $"Q3 {year}",
            "fourth_quarter" => $"Q4 {year}",
            _ => $"{period} {year}",
        };

        private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];
    }
}
