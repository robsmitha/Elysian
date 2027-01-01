using System.Text.Json;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Settings;

namespace Elysian.Application.Features.Stays
{
    /// <summary>One step of a stay's cancellation terms: cancelled this many days before check-in or more, this share of the stay's price comes back</summary>
    /// <param name="DaysBefore">Whole days between the day of cancelling and the day of check-in, where the property is</param>
    /// <param name="Percent">0 to 100</param>
    public sealed record StayCancelTier(int DaysBefore, int Percent);

    /// <summary>
    /// The cancellation terms a site can choose between, and the sum they come to. A pure function of the
    /// terms, the dates and what was paid: nothing here reads a clock or a database. A stay's terms are copied
    /// onto it when it is made, so these lists can change without changing anything a guest agreed to.
    /// </summary>
    public static class StayCancelTerms
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        /// <summary>The steps of a named policy, soonest-to-check-in last. Cancelled later than the last step, nothing comes back.</summary>
        public static IReadOnlyList<StayCancelTier> For(string? policy) => StayCancelPolicies.Normalize(policy) switch
        {
            StayCancelPolicies.Flexible => [new(1, 100)],
            StayCancelPolicies.Strict => [new(30, 100), new(7, 50)],
            StayCancelPolicies.None => [],
            _ => [new(5, 100), new(0, 50)],
        };

        public static string ToJson(IReadOnlyList<StayCancelTier> tiers) => JsonSerializer.Serialize(tiers, Json);

        /// <summary>A stay's own terms. One made before terms existed, or whose terms can't be read, has none: what comes back is the owner's to decide.</summary>
        public static IReadOnlyList<StayCancelTier>? Read(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            try
            {
                var tiers = JsonSerializer.Deserialize<List<StayCancelTier>>(json, Json);
                return tiers == null ? null : [.. tiers.Where(t => t.DaysBefore >= 0 && t.Percent is >= 0 and <= 100).OrderByDescending(t => t.DaysBefore)];
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>The share of the stay's price that comes back if it is cancelled today</summary>
        /// <param name="today">Today's date where the property is</param>
        public static int PercentBack(IReadOnlyList<StayCancelTier> tiers, DateOnly checkIn, DateOnly today)
        {
            var days = checkIn.DayNumber - today.DayNumber;
            return days < 0 ? 0 : tiers.OrderByDescending(t => t.DaysBefore).FirstOrDefault(t => days >= t.DaysBefore)?.Percent ?? 0;
        }

        /// <summary>
        /// What the terms give back if the stay is cancelled today, in cents. The site keeps its share of the
        /// stay's price and returns whatever was paid beyond that: a guest who has only paid a first part
        /// smaller than the share kept gets nothing back, and is never asked for more. A security deposit that
        /// was paid always comes back whole. Never more than is left of what was paid by card.
        /// </summary>
        public static long RefundCents(IReadOnlyList<StayCancelTier> tiers, StayBooking booking, DateOnly today)
        {
            var percent = PercentBack(tiers, booking.CheckIn, today);
            // Whole cents, rounded in the guest's favour
            var kept = booking.TotalCents - (booking.TotalCents * percent + 99) / 100;
            var back = Math.Max(0, booking.NetPaidCents() - Math.Max(0, kept)) + Math.Max(0, booking.DepositPaidCents - booking.DepositKeptCents);
            return Math.Clamp(back, 0, booking.RefundableCents());
        }

        /// <summary>The terms in sentences, for a page or an email. Ours, never a guest's or an owner's words.</summary>
        public static IReadOnlyList<string> Describe(IReadOnlyList<StayCancelTier> tiers)
        {
            var steps = tiers.Where(t => t.Percent > 0).OrderByDescending(t => t.DaysBefore).ToList();
            if (steps.Count == 0)
            {
                return ["This booking can't be refunded if you cancel."];
            }

            var lines = new List<string>();
            foreach (var step in steps)
            {
                var back = step.Percent == 100 ? "a full refund" : $"{step.Percent}% back";
                lines.Add(step.DaysBefore switch
                {
                    0 => $"Cancel any time before check-in for {back}.",
                    1 => $"Cancel at least 1 day before check-in for {back}.",
                    _ => $"Cancel at least {step.DaysBefore} days before check-in for {back}.",
                });
            }
            if (steps[^1].DaysBefore > 0)
            {
                lines.Add("After that, the stay can't be refunded.");
            }
            return lines;
        }
    }
}
