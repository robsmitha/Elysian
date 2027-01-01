namespace Elysian.Infrastructure.Settings
{
    public static class StayConfirmModes
    {
        /// <summary>A guest pays and the stay is theirs at once</summary>
        public const string Instant = "instant";

        /// <summary>A guest asks, the owner says yes or no, and an approved guest is sent a link to pay</summary>
        public const string Request = "request";

        public static string Normalize(string? value) =>
            string.Equals(value?.Trim(), Request, StringComparison.OrdinalIgnoreCase) ? Request : Instant;
    }

    public static class StayPaySchedules
    {
        /// <summary>Everything when the stay is booked</summary>
        public const string Full = "full";

        /// <summary>A part when the stay is booked, and the rest some days before the guest arrives</summary>
        public const string Split = "split";

        public static string Normalize(string? value) =>
            string.Equals(value?.Trim(), Split, StringComparison.OrdinalIgnoreCase) ? Split : Full;
    }

    public static class StayCancelPolicies
    {
        /// <summary>Everything back until the day before check-in</summary>
        public const string Flexible = "flexible";

        /// <summary>Everything back until five days before check-in, then half</summary>
        public const string Moderate = "moderate";

        /// <summary>Everything back until thirty days before, half until seven, then nothing</summary>
        public const string Strict = "strict";

        /// <summary>Nothing back once booked</summary>
        public const string None = "none";

        public static readonly IReadOnlyList<string> All = [Flexible, Moderate, Strict, None];

        public static string Normalize(string? value) =>
            All.FirstOrDefault(p => string.Equals(p, value?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? Moderate;
    }

    /// <summary>
    /// How a stays site takes bookings. A site that has saved nothing gets these values: a guest pays in full
    /// and the stay is theirs at once. A stay keeps the terms it was made under; changing these changes only
    /// stays made afterwards.
    /// </summary>
    public class StaySettings
    {
        public const string SectionName = "Stays";

        public const int MinDepositPercent = 10;
        public const int MaxDepositPercent = 90;
        public const int MinBalanceDays = 1;
        public const int MaxBalanceDays = 180;
        public const int MinDepositReturnDays = 1;
        public const int MaxDepositReturnDays = 30;

        /// <summary>How long an owner has to answer a request before it is declined for them and the nights open again</summary>
        public const int AnswerHours = 24;

        /// <summary>How long an approved guest has to pay before the nights open again</summary>
        public const int PayHours = 24;

        /// <summary>How many days before the rest is due the guest is first sent the link to pay it</summary>
        public const int BalanceReminderDays = 3;

        /// <summary>One of <see cref="StayConfirmModes"/></summary>
        public string ConfirmMode { get; set; } = StayConfirmModes.Instant;

        /// <summary>One of <see cref="StayPaySchedules"/></summary>
        public string PaySchedule { get; set; } = StayPaySchedules.Full;

        /// <summary>With <see cref="StayPaySchedules.Split"/>: the share of the total paid when the stay is booked</summary>
        public int DepositPercent { get; set; } = 30;

        /// <summary>With <see cref="StayPaySchedules.Split"/>: how many days before check-in the rest is due</summary>
        public int BalanceDaysBefore { get; set; } = 30;

        /// <summary>One of <see cref="StayCancelPolicies"/>: what a guest gets back if they cancel</summary>
        public string CancelPolicy { get; set; } = StayCancelPolicies.Moderate;

        /// <summary>How many days after check-out a security deposit goes back by itself</summary>
        public int DepositReturnDays { get; set; } = 7;

        /// <summary>The email before check-in waits until the guest has signed their agreement. It holds nothing else: not the confirmation, nor anything about money.</summary>
        public bool HoldArrivalUntilSigned { get; set; }

        public const int MostReplies = 20;

        /// <summary>Answers the owner writes often, to start a message from</summary>
        public List<string> SavedReplies { get; set; } = [];
    }
}
