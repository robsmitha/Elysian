using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.Briefings.Commands
{
    /// <summary>
    /// market-watch (robsmitha.com docs/market-briefings-review.md, Part 6): before the morning digests and after the
    /// evening's filings, refreshes what a digest reads that the other jobs keep less fresh: insiders' trades, the
    /// earnings calendar of stocks reporting yesterday or today, and headlines when anyone has them on. Saved data only
    /// changes; nothing is sent. Only for the sites in Briefings:Tenants, and only when someone has briefings on.
    /// </summary>
    /// <returns>Counts only, for the log</returns>
    public record WatchMarketCommand : IRequest<string>;

    public class WatchMarketCommandHandler(ElysianContext context, IMarketData market, MarketJobPacing pacing, IOptions<BriefingsSettings> hostSettings,
        IMultiTenantContextAccessor<ElysianTenantInfo> tenants, TimeProvider clock, ILogger<WatchMarketCommandHandler> logger)
        : IRequestHandler<WatchMarketCommand, string>
    {
        public const string NotTheTime = "Not the time: it runs about 6:15 AM on weekdays and 8:45 PM Sunday to Friday, New York time";

        /// <summary>The morning run, before the earliest digest is built (4:30 AM for 5 AM) can't help, so it serves 7:00 and later</summary>
        public static readonly (TimeOnly From, TimeOnly To) Morning = (new(6, 0), new(6, 45));

        public static readonly (TimeOnly From, TimeOnly To) Evening = (new(20, 30), new(21, 15));

        /// <summary>What it refreshes is asked for again when older than this</summary>
        public static readonly TimeSpan FreshFor = TimeSpan.FromHours(1);

        public const int MaxPasses = 5;

        public async Task<string> Handle(WatchMarketCommand request, CancellationToken cancellationToken)
        {
            if (!SendDueBriefingsCommandHandler.IsListed(hostSettings.Value, tenants)) return SendDueBriefingsCommandHandler.NotListed;

            var newYork = MarketTime.ToNewYork(clock.GetUtcNow());
            var today = DateOnly.FromDateTime(newYork);
            var time = TimeOnly.FromDateTime(newYork);
            var morning = MarketTime.IsWeekday(today) && time >= Morning.From && time < Morning.To;
            var evening = today.DayOfWeek != DayOfWeek.Saturday && time >= Evening.From && time < Evening.To;
            if (!morning && !evening) return NotTheTime;

            var on = await context.BriefingSettings.AsNoTracking().Where(s => s.On && s.PausedReason == null).Select(s => s.Sections).ToListAsync(cancellationToken);
            if (on.Count == 0) return "Nobody has briefings on";
            var insidersOn = on.Any(s => BriefingSections.Parse(s).Contains(BriefingSections.Insiders));
            var earningsOn = on.Any(s => BriefingSections.Parse(s).Contains(BriefingSections.Earnings));
            var headlinesOn = on.Any(s => BriefingSections.Parse(s).Contains(BriefingSections.Headlines));

            var (_, stocks) = await HoldingLots.TenantSymbolsAsync(context, cancellationToken);
            if (stocks.Count == 0) return "No stocks";

            // Stocks whose report was yesterday or today, by the calendar the evening close job keeps
            var reporting = new List<string>();
            if (earningsOn)
            {
                var calendar = await market.GetEarningsAsync(stocks, today, MarketCaller.Job, cancellationToken);
                reporting = [.. calendar.Values.Where(v => v.Value.Any(e => e.Date >= today.AddDays(-1) && e.Date <= today)).Select(v => v.Key)];
            }

            List<string> insidersLeft = insidersOn ? [.. stocks] : [];
            List<string> earningsLeft = [.. reporting];
            List<string> newsLeft = headlinesOn ? [.. stocks] : [];
            var (insiders, earnings, news) = (0, 0, 0);
            for (var pass = 0; pass < MaxPasses && insidersLeft.Count + earningsLeft.Count + newsLeft.Count > 0; pass++)
            {
                TimeSpan? wait = null;
                if (insidersLeft.Count > 0)
                {
                    var batch = await market.GetInsiderTradesAsync(insidersLeft, today, MarketCaller.Job, cancellationToken, FreshFor);
                    insiders += batch.Fetched;
                    insidersLeft = [.. batch.Waiting];
                    wait = batch.RetryAfter;
                }
                if (insidersLeft.Count == 0 && earningsLeft.Count > 0)
                {
                    var batch = await market.GetEarningsAsync(earningsLeft, today, MarketCaller.Job, cancellationToken, FreshFor);
                    earnings += batch.Fetched;
                    earningsLeft = [.. batch.Waiting];
                    wait = batch.RetryAfter;
                }
                if (insidersLeft.Count == 0 && earningsLeft.Count == 0 && newsLeft.Count > 0)
                {
                    var batch = await market.GetNewsAsync(newsLeft, today, false, MarketCaller.Job, cancellationToken, FreshFor);
                    news += batch.Fetched;
                    newsLeft = [.. batch.Waiting];
                    wait = batch.RetryAfter;
                }
                if (insidersLeft.Count + earningsLeft.Count + newsLeft.Count == 0) break;
                await pacing.WaitAsync(wait ?? TimeSpan.FromMinutes(1), cancellationToken);
            }

            var left = insidersLeft.Count + earningsLeft.Count + newsLeft.Count;
            var line = $"Refreshed insiders for {insiders}, earnings for {earnings} of {reporting.Count} reporting, headlines for {news}"
                + (left > 0 ? $"; {left} left" : "");
            logger.LogInformation("Market watch: {Line}", line);
            return line;
        }
    }
}
