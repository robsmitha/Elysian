using Elysian.Application.Interfaces;
using Elysian.Domain.Security;
using FluentValidation;
using MediatR;

namespace Elysian.Application.Features.Investments.Queries
{
    /// <summary>
    /// Words in a company's recent filings, for the assistant's search_filings (robsmitha.com
    /// docs/markets-assistant-review.md, Phase 5): the newest 10-K, up to two 10-Qs and up to three 8-Ks filed since a
    /// date, with an earnings 8-K's results release. The terms are matched here and go nowhere: the SEC is asked only
    /// for the company's filings, as the 8-K list already does.
    /// </summary>
    /// <param name="Forms">Any of "10-K", "10-Q", "8-K"; all three when empty</param>
    /// <param name="Since">The oldest filing date; about 13 months back when not given</param>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record SearchFilingsQuery(string Symbol, List<string> Terms, List<string>? Forms = null, DateOnly? Since = null) : IRequest<FilingSearchModel>;

    /// <param name="Listed">False when the SEC doesn't list it: a fund, or a company that doesn't file US reports</param>
    /// <param name="Missing">Forms asked for with nothing filed since <see cref="Since"/></param>
    /// <param name="RetryInSeconds">When something couldn't be read: about when to ask again</param>
    public sealed record FilingSearchModel(string Symbol, bool Listed, string? Company, DateOnly Since, List<FilingPassageModel> Passages,
        List<FilingReadModel> Read, List<FilingNotReadModel> NotRead, List<string> Missing, int? RetryInSeconds, bool ProviderFailed);

    /// <param name="Id">"f1" to "f6": what a quote names</param>
    /// <param name="Part">"report", or "exhibit 99.1" for an 8-K's results release</param>
    /// <param name="Terms">The terms it holds, as asked</param>
    public sealed record FilingPassageModel(string Id, string Form, DateOnly Filed, DateOnly? Period, string Part, string Section, string Url, string Text,
        List<string> Terms);

    /// <param name="Mentions">Any of the terms is somewhere in it</param>
    /// <param name="Cut">Only its first part was read</param>
    public sealed record FilingReadModel(string Form, DateOnly Filed, DateOnly? Period, List<string> Items, string Part, string Url, bool Mentions, bool Cut);

    public sealed record FilingNotReadModel(string Form, DateOnly Filed, string Part, string Url);

    public class SearchFilingsQueryValidator : AbstractValidator<SearchFilingsQuery>
    {
        public static readonly IReadOnlyList<string> Forms = ["10-K", "10-Q", "8-K"];

        public SearchFilingsQueryValidator()
        {
            RuleFor(q => q.Symbol).Must(s => s != null && InvestmentMath.IsSymbol(InvestmentMath.Normalize(s)))
                .WithMessage("That isn't a symbol: use letters, numbers, a dot or a dash, up to 12.");
            RuleFor(q => q.Terms).NotNull().Must(t => t.Count(x => !string.IsNullOrWhiteSpace(x)) is > 0 and <= FilingSearch.MaxTerms)
                .WithMessage($"Give 1 to {FilingSearch.MaxTerms} words or short phrases to find.");
            RuleForEach(q => q.Terms).Must(t => t == null || t.Trim().Length is >= 2 and <= FilingSearch.MaxTermLength)
                .WithMessage($"Each term is 2 to {FilingSearch.MaxTermLength} characters.");
            RuleForEach(q => q.Forms).Must(f => Forms.Contains(f?.Trim().ToUpperInvariant())).WithMessage("forms are 10-K, 10-Q and 8-K.");
        }
    }

    public class SearchFilingsQueryHandler(IFilingText filings, TimeProvider clock) : IRequestHandler<SearchFilingsQuery, FilingSearchModel>
    {
        /// <summary>Long enough to reach the last 10-K most of the year</summary>
        public const int DefaultDays = 400;
        public const int MostYears = 3;

        public async Task<FilingSearchModel> Handle(SearchFilingsQuery request, CancellationToken cancellationToken)
        {
            var symbol = InvestmentMath.Normalize(request.Symbol);
            var today = MarketTime.NewYorkDate(clock.GetUtcNow());
            var since = request.Since is DateOnly asked
                ? (asked > today ? today : asked < today.AddYears(-MostYears) ? today.AddYears(-MostYears) : asked)
                : today.AddDays(-DefaultDays);
            var forms = request.Forms is { Count: > 0 } f
                ? f.Select(x => x.Trim().ToUpperInvariant()).Distinct().ToList()
                : [.. SearchFilingsQueryValidator.Forms];
            var terms = request.Terms.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToList();

            var texts = await filings.GetAsync(symbol, forms, since, cancellationToken);
            if (!texts.Listed) return new FilingSearchModel(symbol, false, null, since, [], [], [], [], null, false);

            var (hits, mentioned) = FilingSearch.Pick(texts.Read, terms);
            var passages = hits.Select((h, i) =>
            {
                var d = texts.Read[h.Document];
                return new FilingPassageModel($"f{i + 1}", d.Form, d.FiledOn, d.Period, d.Part, h.Section, d.Url, h.Text, [.. h.Terms]);
            }).ToList();
            var read = texts.Read.Select((d, i) => new FilingReadModel(d.Form, d.FiledOn, d.Period, [.. d.Items], d.Part, d.Url, mentioned.Contains(i), d.Cut)).ToList();
            var notRead = texts.NotRead.Select(n => new FilingNotReadModel(n.Form, n.FiledOn, n.Part, n.Url)).ToList();
            int? retry = texts.RetryAfter is TimeSpan r ? (int)Math.Ceiling(Math.Max(1, r.TotalSeconds)) : null;
            return new FilingSearchModel(symbol, true, texts.Company, since, passages, read, notRead, [.. texts.Missing], retry, texts.ProviderFailed);
        }
    }
}
