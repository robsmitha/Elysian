namespace Elysian.Application.Features.Investments.Models
{
    /// <summary>Why the person owns or watches a stock, what would change their mind, and what their checks say now</summary>
    /// <param name="Version">The newest version, sent back with a save so two tabs don't overwrite each other; 0 when nothing is written</param>
    /// <param name="ReviewDue">The day to look again has come</param>
    /// <param name="Earlier">What it said before, newest first</param>
    public record StockNoteModel(string Symbol, bool Owned, bool Watching, int Version, string Why, string ChangeMind, DateOnly? ReviewOn, bool ReviewDue,
        IReadOnlyList<StockCheckModel> Checks, DateTimeOffset? ChangedAt, IReadOnlyList<StockNoteVersionModel> Earlier, int MostChecks);

    /// <param name="Value">A price in today's share units, or a percent; null for a filing check</param>
    /// <param name="State">met, not_met or not_known</param>
    /// <param name="Detail">What it was judged on, or why it isn't known</param>
    public record StockCheckModel(string Kind, decimal? Value, string Words, string State, string Detail, DateOnly? Since);

    /// <param name="Checks">Each check in words, with the level as it was set</param>
    public record StockNoteVersionModel(int Version, DateTimeOffset SavedAt, string Why, string ChangeMind, DateOnly? ReviewOn, IReadOnlyList<string> Checks);
}
