namespace Elysian.Application.Features.Investments.Models
{
    /// <summary>A company's reported figures by quarter or year, and similar companies' key numbers</summary>
    /// <param name="Listed">False when the SEC doesn't list it: a fund, or a company that doesn't file US reports</param>
    /// <param name="Waiting">Figures that couldn't be read this time; <see cref="RetryInSeconds"/> says when to ask again</param>
    public sealed record CompanyFiguresModel(string Symbol, bool Listed, string? Company, long? Cik, string Periods, List<FigureModel> Figures,
        List<string> Waiting, int? RetryInSeconds, bool ProviderFailed, PeersModel? Peers);

    /// <param name="Concept">The SEC tag read ("us-gaap:Revenues")</param>
    /// <param name="Label">What was read: the figure's label, or the tag's own when it measures something a little different</param>
    /// <param name="Unit">usd, shares, usd-per-share or percent</param>
    /// <param name="Merged">Some periods came from another tag for the same figure (revenue)</param>
    /// <param name="NotReported">The company doesn't report this figure under any of its tags</param>
    public sealed record FigureModel(string Key, string Label, string Unit, string? Concept, bool Merged, bool NotReported, List<FigurePeriodModel> Periods);

    /// <param name="Url">The filing's index page on sec.gov</param>
    /// <param name="WorkedOut">A quarter no filing gives, worked out from two that do</param>
    /// <param name="FirstReported">The value first reported, when a later filing changed it</param>
    /// <param name="ChangeFromYearBefore">In percent, against the same period a year earlier</param>
    public sealed record FigurePeriodModel(DateOnly? Start, DateOnly End, decimal Value, string Form, DateOnly Filed, string? Url, string? WorkedOut,
        decimal? FirstReported, DateOnly? FirstFiled, string? FirstForm, decimal? ChangeFromYearBefore);

    /// <param name="Company">The company's own key numbers, to compare with</param>
    /// <param name="Waiting">Peers whose numbers couldn't be read this time</param>
    public sealed record PeersModel(DateOnly AsOf, PeerModel? Company, List<PeerModel> Peers, List<string> Waiting);

    public sealed record PeerModel(string Symbol, string? Name, string? Industry, List<KeyNumberModel>? KeyNumbers);
}
