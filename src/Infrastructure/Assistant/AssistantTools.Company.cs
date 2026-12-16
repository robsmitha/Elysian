using System.Globalization;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Features.Assistant.Models;

namespace Elysian.Infrastructure.Assistant
{
    /// <summary>
    /// get_company_figures (robsmitha.com docs/markets-assistant-review.md, Phase 3): a company's reported figures from
    /// its 10-Ks and 10-Qs, each with its period, form, filing date and link, and similar companies' key numbers.
    /// Growth and margins are worked out on the server; the model only reads them.
    /// </summary>
    public partial class AssistantTools
    {
        public const string CompanyFiguresTool = "get_company_figures";

        /// <summary>One symbol's history is fetched from Massive a question (Part 2 §4); later ones say one at a time</summary>
        private bool historyFetched;

        /// <summary>A new question: what one question may do (fetch a symbol's history) starts again</summary>
        public void NewQuestion() => historyFetched = false;

        private static ToolDefinition CompanyFiguresDefinition() =>
            Def(CompanyFiguresTool,
                "A company's figures as its SEC 10-Ks and 10-Qs report them, by quarter or year, each with its period, filing and change from a year before. With revenue and a profit, its margin. peers adds up to 5 similar companies' key numbers (Finnhub). A quarter no filing gives is worked out and says how; a figure a later filing changed gives the first one reported. Spending a company doesn't report as a line (AI, for one) isn't here.",
                $$"""
                "symbol": { "type": "string" },
                "company": { "type": "string", "description": "A company name to look up when the symbol isn't known." },
                "figures": { "type": "array", "items": { "type": "string", "enum": [{{string.Join(", ", CompanyFigures.Keys.Select(k => $"\"{k}\""))}}] }, "description": "Up to 6. rd is research and development; capex, capital spending." },
                "periods": { "type": "string", "enum": ["quarters", "years"], "description": "Default: years." },
                "count": { "type": "integer", "description": "How many periods, 1 to 8. Default: 4." },
                "peers": { "type": "boolean" }
                """, "\"figures\"");

        private async Task<(object, string, AssistantChart?)> CompanyFiguresAsync(ToolInput input, CancellationToken ct)
        {
            var (symbol, instead) = await SymbolAsync(input, ct);
            if (instead != null) return (instead, "A company search", null);
            var figures = input.StrList("figures") ?? [];
            var periods = input.Str("periods")?.Trim().ToLowerInvariant() ?? FigureMath.Years;
            var count = input.Int("count") ?? 4;
            var m = await AskAsync(new GetCompanyFiguresQuery(symbol, figures, periods, count, input.Bool("peers") == true), ct);

            if (!m.Listed)
            {
                return (new { symbol = m.Symbol, found = false, note = $"The SEC has no reports for {m.Symbol}: a fund, or a company that doesn't file US reports." },
                    $"Company figures: {m.Symbol}", null);
            }
            var notes = new List<string>();
            if (m.Waiting.Count > 0)
            {
                notes.Add($"Couldn't be read from the SEC just now: {string.Join(", ", m.Waiting)}{(m.RetryInSeconds is int s ? $"; ask again in about {Math.Max(1, (s + 59) / 60)} minute{(s > 60 ? "s" : "")}" : "")}. Don't use other figures in their place.");
            }
            if (m.Figures.Any(f => f.NotReported)) notes.Add("A figure marked not_reported isn't in the company's filings under the usual tags: say it isn't reported, never a guess.");
            return (new
            {
                provider = From.Sec,
                symbol = m.Symbol,
                company = m.Company,
                periods = m.Periods,
                figures = m.Figures.Select(FigureFacts).ToList(),
                peers = m.Peers == null ? null : PeerFacts(m.Peers),
                notes,
            }, $"Company figures: {m.Symbol}", null);
        }

        private static object FigureFacts(FigureModel f)
        {
            var unit = f.Unit switch
            {
                "shares" => Units.Shares,
                "percent" => Units.Percent,
                _ => Units.Usd,
            };
            return new
            {
                figure = f.Key,
                label = f.Label,
                per_share = f.Unit == "usd-per-share" ? true : (bool?)null,
                not_reported = f.NotReported ? true : (bool?)null,
                merged = f.Merged ? "earlier periods come from another tag for the same figure" : null,
                periods = f.Periods.Select(p => new
                {
                    period = PeriodName(p),
                    date = Day(p.End),
                    form = p.Form,
                    filed = Day(p.Filed),
                    url = p.Url,
                    worked_out = p.WorkedOut,
                    restated = p.FirstReported is decimal first ? new
                    {
                        note = $"first reported in the {p.FirstForm} filed {(p.FirstFiled is DateOnly d ? Day(d) : "earlier")}, then changed",
                        facts = Facts(F($"{f.Label}, first reported", first, unit)),
                    } : null,
                    facts = Facts(F(f.Label, p.Value, unit), F("Change from a year before", p.ChangeFromYearBefore, Units.Percent)),
                }).ToList(),
            };
        }

        /// <summary>"Quarter ended Sep 30, 2026", "Year ended Jun 30, 2026", "On Sep 30, 2026" for a balance</summary>
        private static string PeriodName(FigurePeriodModel p)
        {
            var end = p.End.ToString("MMM d, yyyy", CultureInfo.InvariantCulture);
            if (p.Start is not DateOnly start) return $"On {end}";
            var days = p.End.DayNumber - start.DayNumber + 1;
            return days >= 350 ? $"Year ended {end}" : days <= 100 ? $"Quarter ended {end}" : $"{Math.Round(days / 30.44m)} months ended {end}";
        }

        private static object PeerFacts(PeersModel p)
        {
            object? One(PeerModel? x) => x == null ? null : new
            {
                symbol = x.Symbol,
                name = x.Name,
                industry = x.Industry,
                facts = Facts([.. (x.KeyNumbers ?? []).Select(k => F(k.Label, k.Value, k.Unit switch
                {
                    KeyNumberUnits.Dollars => Units.Usd,
                    KeyNumberUnits.Percent => Units.Percent,
                    _ => Units.Ratio,
                }))]),
            };
            return new
            {
                provider = From.Finnhub,
                as_of = Day(p.AsOf),
                note = "Finnhub's grouping of similar companies, and its latest key numbers, over the last 12 months where that applies",
                company = One(p.Company),
                peers = p.Peers.Select(One).ToList(),
                waiting = p.Waiting.Count > 0 ? p.Waiting : null,
            };
        }
    }
}
