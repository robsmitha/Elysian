using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Features.Scanners;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using FluentValidation;
using MediatR;

namespace Elysian.Application.Features.Investments.Queries
{
    /// <summary>
    /// What to know before a stock reports, from two weeks before until five market days after. Asked apart from the
    /// stock's page, so a slow answer from the SEC never holds up its prices.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetEarningsPreviewQuery(string Symbol) : IRequest<EarningsPreviewModel>;

    public class GetEarningsPreviewQueryValidator : AbstractValidator<GetEarningsPreviewQuery>
    {
        public GetEarningsPreviewQueryValidator()
        {
            RuleFor(q => q.Symbol).Must(s => InvestmentMath.IsSymbol(s?.Trim().ToUpperInvariant())).WithMessage(StockNotes.SymbolMessage);
        }
    }

    public class GetEarningsPreviewQueryHandler(IMarketData market, IMarketFacts facts, ISender sender, ScannerPages scanners, TimeProvider clock)
        : IRequestHandler<GetEarningsPreviewQuery, EarningsPreviewModel>
    {
        /// <summary>Two years of closes are kept, so older results have no price to go with</summary>
        private const int YearsBack = 2;

        public async Task<EarningsPreviewModel> Handle(GetEarningsPreviewQuery request, CancellationToken cancellationToken)
        {
            var symbol = InvestmentMath.Normalize(request.Symbol);
            var today = MarketTime.NewYorkDate(clock.GetUtcNow());

            // What is saved decides whether there's a report to show, before anything slow is asked for
            var results = (await facts.GetResultsAsync([symbol], today.AddYears(-YearsBack), cancellationToken)).GetValueOrDefault(symbol) ?? [];
            var estimates = await facts.GetEstimatesAsync(symbol, today.AddDays(-EarningsFacts.SameReportDays), cancellationToken);
            var calendar = await market.GetEarningsAsync([symbol], today, MarketCaller.Page, cancellationToken);
            var next = InvestmentStock.NextReport(calendar.Values.GetValueOrDefault(symbol), today);
            if (EarningsPreview.Report(results, estimates, next, today) is not { } report) return new EarningsPreviewModel(symbol, PreviewStages.None);

            var (first, last) = EarningsPreview.Expected(estimates, report);
            var result = report.Result;
            var closes = InvestmentStock.Closes(await market.GetClosesAsync(symbol, today.AddYears(-YearsBack), cancellationToken)).Closes;
            var reaction = result == null ? null : EarningsPreview.Reaction(result, closes.ToDictionary(c => c.Date, c => c.Close));

            var eps = await market.GetEpsAsync([symbol], MarketCaller.Page, cancellationToken);
            var figures = await sender.Send(new GetCompanyFiguresQuery(symbol, ["revenue", "gross_profit", "operating_income"], FigureMath.Quarters, 4, false), cancellationToken);
            var pending = new List<string>();
            if (eps.Waiting.Contains(symbol)) pending.Add("quarters");
            if (figures.Waiting.Count > 0) pending.Add("business");
            var waits = new[] { eps.Waiting.Contains(symbol) ? eps.RetryAfter?.TotalSeconds : null, figures.Waiting.Count > 0 ? figures.RetryInSeconds : null }.Where(w => w > 0).ToList();

            return new EarningsPreviewModel(symbol, report.Stage, report.ReportOn, report.When,
                first != null && last != null && first.ReportDate != last.ReportDate ? first.ReportDate : null,
                Expected(last?.EpsEstimate ?? result?.EpsEstimate ?? (result == null ? next?.EpsExpected : null), first?.EpsEstimate, result?.EpsActual),
                Expected(last?.RevenueEstimate ?? result?.RevenueEstimate, first?.RevenueEstimate, result?.RevenueActual),
                first?.SeenOn, reaction?.Percent, reaction?.Day,
                [.. (eps.Values.GetValueOrDefault(symbol) ?? []).Select(q => new EpsModel(q.Period, q.Expected, q.Actual,
                    q.SurprisePercent is decimal s ? Math.Round(s, 2, MidpointRounding.AwayFromZero) : null))],
                EarningsPreview.Moves(results, closes, report.ReportOn), EarningsPreview.Business(figures),
                report.Stage == PreviewStages.After ? [] : await SignalsAsync(symbol, today, report.ReportOn, cancellationToken),
                pending, waits.Count > 0 ? (int)Math.Ceiling(waits.Min()!.Value) : null);
        }

        private static ExpectedModel? Expected(decimal? estimate, decimal? first, decimal? actual) =>
            estimate == null && actual == null ? null : new ExpectedModel(estimate, first != estimate ? first : null, actual);

        /// <summary>The person's own open signals on the stock with the report inside the days they have left</summary>
        private async Task<IReadOnlyList<PreviewSignalModel>> SignalsAsync(string symbol, DateOnly today, DateOnly report, CancellationToken cancellationToken)
        {
            if (!scanners.Available) return [];
            var open = await scanners.SignalsAsync(o => o.Signal.Symbol == symbol && o.State != OutcomeStates.Closed, ScannerPages.MostSignals, cancellationToken);
            var away = report <= today ? 0 : MarketCalendar.MarketDaysBetween(today, report);
            return [.. open.Where(s => away <= (s.DaysLeft ?? s.HorizonBars)).Select(s => new PreviewSignalModel(s.SignalId, s.Line))];
        }
    }
}
