using System.Text.Json.Serialization;

namespace Elysian.Domain.Responses.Fred
{
    // FRED's answers (https://fred.stlouisfed.org/docs/api/fred/), only the fields used. Values come as strings:
    // "." is FRED's blank (a day or month with no value), never zero.

    /// <summary>fred/series/observations</summary>
    public class FredObservations
    {
        [JsonPropertyName("count")] public int Count { get; set; }
        [JsonPropertyName("observations")] public List<FredObservationRecord>? Observations { get; set; }
    }

    public class FredObservationRecord
    {
        /// <summary>yyyy-MM-dd: the day, or the first of the month for a monthly series</summary>
        [JsonPropertyName("date")] public string? Date { get; set; }

        /// <summary>A number as text, or "." for none</summary>
        [JsonPropertyName("value")] public string? Value { get; set; }
    }

    /// <summary>fred/releases/dates</summary>
    public class FredReleaseDates
    {
        [JsonPropertyName("count")] public int Count { get; set; }
        [JsonPropertyName("offset")] public int Offset { get; set; }
        [JsonPropertyName("limit")] public int Limit { get; set; }
        [JsonPropertyName("release_dates")] public List<FredReleaseDateRecord>? ReleaseDates { get; set; }
    }

    public class FredReleaseDateRecord
    {
        [JsonPropertyName("release_id")] public int ReleaseId { get; set; }
        [JsonPropertyName("date")] public string? Date { get; set; }
    }
}
