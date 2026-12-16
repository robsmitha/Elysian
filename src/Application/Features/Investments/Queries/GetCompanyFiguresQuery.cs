using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Security;
using FluentValidation;
using MediatR;

namespace Elysian.Application.Features.Investments.Queries
{
    /// <summary>
    /// A company's reported figures by quarter or year, from its 10-Ks and 10-Qs, for the assistant's
    /// get_company_figures (robsmitha.com docs/markets-assistant-review.md, Phase 3). With <see cref="Peers"/>, up to
    /// 5 similar companies' key numbers beside its own.
    /// </summary>
    /// <param name="Figures"><see cref="CompanyFigures.Keys"/></param>
    /// <param name="Periods"><see cref="FigureMath.Quarters"/> or <see cref="FigureMath.Years"/></param>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetCompanyFiguresQuery(string Symbol, List<string> Figures, string Periods = FigureMath.Years, int Count = 4, bool Peers = false)
        : IRequest<CompanyFiguresModel>;

    public class GetCompanyFiguresQueryValidator : AbstractValidator<GetCompanyFiguresQuery>
    {
        /// <summary>Each figure is one to three calls to the SEC the first time in a day</summary>
        public const int MaxFigures = 6;

        public GetCompanyFiguresQueryValidator()
        {
            RuleFor(q => q.Symbol).Must(s => s != null && InvestmentMath.IsSymbol(InvestmentMath.Normalize(s)))
                .WithMessage("That isn't a symbol: use letters, numbers, a dot or a dash, up to 12.");
            RuleFor(q => q.Figures).NotNull().Must(f => f.Count is > 0 and <= MaxFigures).WithMessage($"Ask for 1 to {MaxFigures} figures.");
            RuleForEach(q => q.Figures).Must(f => CompanyFigures.Find(f) != null).WithMessage($"Figures are {string.Join(", ", CompanyFigures.Keys)}.");
            RuleFor(q => q.Periods).Must(p => p is FigureMath.Quarters or FigureMath.Years).WithMessage("periods is quarters or years.");
            RuleFor(q => q.Count).InclusiveBetween(1, FigureMath.MaxPeriods);
        }
    }

    public class GetCompanyFiguresQueryHandler(ICompanyFigures figures, IMarketData market, TimeProvider clock)
        : IRequestHandler<GetCompanyFiguresQuery, CompanyFiguresModel>
    {
        /// <summary>A tag with nothing newer than this is a tag the company stopped using: its other tags are tried</summary>
        private const int StaleTagDays = 550;

        public async Task<CompanyFiguresModel> Handle(GetCompanyFiguresQuery request, CancellationToken cancellationToken)
        {
            var symbol = InvestmentMath.Normalize(request.Symbol);
            var today = MarketTime.NewYorkDate(clock.GetUtcNow());
            var wanted = request.Figures.Select(f => CompanyFigures.Find(f)!).DistinctBy(f => f.Key).ToList();

            // 1. Each figure's first tag, or all of a merged figure's
            var first = wanted.SelectMany(f => f.Merge ? f.Tags : f.Tags.Take(1)).Select(t => t.Key).Distinct().ToList();
            var read = await figures.GetAsync(symbol, first, cancellationToken);
            if (!read.Listed)
            {
                return new CompanyFiguresModel(symbol, false, null, null, request.Periods, [], [], null, false, null);
            }
            var facts = new Dictionary<string, IReadOnlyList<ConceptFact>>(read.Facts);
            var waiting = new HashSet<string>(read.Waiting);
            var retry = read.RetryAfter;
            var failed = read.ProviderFailed;

            // 2. A figure whose first tag has nothing recent tries its others
            var more = wanted.Where(f => !f.Merge && !waiting.Contains(f.Tags[0].Key) && !Recent(f, f.Tags[0], facts, today))
                .SelectMany(f => f.Tags.Skip(1)).Select(t => t.Key).Except(first).Distinct().ToList();
            if (more.Count > 0 && read.Cik != null)
            {
                var extra = await figures.GetAsync(symbol, more, cancellationToken);
                foreach (var (key, list) in extra.Facts) facts[key] = list;
                waiting.UnionWith(extra.Waiting);
                retry = extra.RetryAfter ?? retry;
                failed |= extra.ProviderFailed;
            }

            // 3. Each figure's periods, then margins where revenue is beside a profit
            var series = wanted.ToDictionary(f => f.Key, f => FigureMath.Series(f, facts, request.Periods, request.Count));
            var models = new List<FigureModel>();
            var stillWaiting = new List<string>();
            foreach (var figure in wanted)
            {
                var s = series[figure.Key];
                if (s.Tag == null && figure.Tags.Any(t => waiting.Contains(t.Key)))
                {
                    stillWaiting.Add(figure.Key);
                    continue;
                }
                models.Add(new FigureModel(figure.Key, s.Tag?.Label ?? figure.Label, Unit(figure.Unit), s.Tag?.Key, s.Merged, s.Tag == null,
                    [.. s.Periods.Select(p => Period(p, read.Cik))]));
            }
            if (series.TryGetValue("revenue", out var revenue) && revenue.Periods.Count > 0)
            {
                foreach (var (key, label) in CompanyFigures.Margins)
                {
                    if (!series.TryGetValue(key, out var profit) || profit.Periods.Count == 0) continue;
                    var margin = FigureMath.Margin(profit.Periods, revenue.Periods, $"{CompanyFigures.Find(key)!.Label.ToLowerInvariant()} divided by revenue");
                    if (margin.Count > 0) models.Add(new FigureModel(label.ToLowerInvariant().Replace(' ', '_'), label, "percent", null, false, false, [.. margin.Select(p => Period(p, read.Cik))]));
                }
            }

            var peers = request.Peers ? await PeersAsync(symbol, today, cancellationToken) : null;
            return new CompanyFiguresModel(symbol, true, read.Company, read.Cik, request.Periods, models, stillWaiting,
                stillWaiting.Count > 0 && retry is TimeSpan r ? Math.Max(1, (int)Math.Ceiling(r.TotalSeconds)) : null, failed, peers);
        }

        private static bool Recent(FigureDefinition figure, ConceptTag tag, IReadOnlyDictionary<string, IReadOnlyList<ConceptFact>> facts, DateOnly today) =>
            facts.TryGetValue(tag.Key, out var list) && list.Any(f => f.Unit == figure.Unit && f.End.DayNumber >= today.DayNumber - StaleTagDays);

        private static string Unit(string secUnit) => secUnit switch
        {
            CompanyFigures.Usd => "usd",
            CompanyFigures.Shares => "shares",
            _ => "usd-per-share",
        };

        private static FigurePeriodModel Period(FigurePeriod p, long? cik) =>
            new(p.Start, p.End, p.Value, p.Form, p.Filed, cik is long id ? CompanyFigures.FilingUrl(id, p.Accession) : null, p.WorkedOut,
                p.FirstReported, p.FirstFiled, p.FirstForm, p.ChangeFromYearBefore);

        /// <summary>Up to 5 similar companies, by Finnhub's grouping, with their key numbers and the company's own</summary>
        private async Task<PeersModel> PeersAsync(string symbol, DateOnly today, CancellationToken cancellationToken)
        {
            var found = await market.GetPeersAsync([symbol], MarketCaller.Page, cancellationToken);
            var peers = found.Values.TryGetValue(symbol, out var list) ? list.ToList() : [];
            var all = peers.Append(symbol).ToList();
            var metrics = await market.GetMetricsAsync(all, MarketCaller.Page, cancellationToken, withKeyNumbers: true);
            var profiles = await market.GetProfilesAsync(all, MarketCaller.Page, cancellationToken);
            PeerModel Model(string s) => new(s, profiles.Values.GetValueOrDefault(s)?.Name, profiles.Values.GetValueOrDefault(s)?.Industry,
                InvestmentStock.KeyNumbers(metrics.Values.GetValueOrDefault(s)));
            var waiting = found.Waiting.Contains(symbol) ? [symbol]
                : peers.Where(p => metrics.Waiting.Contains(p) || !metrics.Values.ContainsKey(p)).ToList();
            return new PeersModel(today, Model(symbol), [.. peers.Where(p => !waiting.Contains(p)).Select(Model)], waiting);
        }
    }
}
