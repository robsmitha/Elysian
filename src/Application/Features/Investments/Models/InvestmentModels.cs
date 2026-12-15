namespace Elysian.Application.Features.Investments.Models
{
    // What the Investments page shows (robsmitha.com docs/investments-plan.md). Amounts are dollars; a null means
    // "not known" and is shown as a dash, never as zero.

    public static class PriceSources
    {
        /// <summary>A price from the market data provider, as fresh as the rules allow</summary>
        public const string Live = "live";

        /// <summary>The last price saved, because a newer one couldn't be had</summary>
        public const string LastKnown = "last-known";

        /// <summary>The brokerage's own price, from its last sync through Plaid</summary>
        public const string Bank = "bank";
    }

    public static class HoldingKinds
    {
        public const string Stock = "stock";
        public const string Fund = "fund";
        public const string MutualFund = "mutual-fund";
        public const string Cash = "cash";
        public const string Other = "other";
    }

    /// <param name="Session">The provider's session name, or null when worked out from the clock</param>
    /// <param name="SessionDate">The New York trading day the prices' "today" belongs to</param>
    /// <param name="Known">False when the provider couldn't be asked and this is a guess from the clock</param>
    public record MarketStateModel(bool IsOpen, string? Session, string? Holiday, DateOnly SessionDate, bool Known);

    public record SharesAsOfModel(string Institution, DateTimeOffset SyncedAt);

    public record HoldingAccountModel(string Name, string? Mask, decimal Shares, decimal Worth);

    public record RangeModel(decimal Low, decimal High, decimal At);

    public record HoldingRowModel
    {
        public string? Symbol { get; init; }
        public string Name { get; init; } = "";
        public string Kind { get; init; } = HoldingKinds.Other;
        public decimal Shares { get; init; }
        public decimal? Price { get; init; }
        public string PriceSource { get; init; } = PriceSources.Bank;
        public DateTimeOffset? PriceAsOf { get; init; }

        /// <summary>For a price from the bank: the day the bank priced it</summary>
        public DateOnly? BankPriceAsOf { get; init; }

        /// <summary>Why a holding isn't priced live, in words for the page</summary>
        public string? Note { get; init; }

        public decimal? DayChange { get; init; }
        public decimal? DayChangePercent { get; init; }
        public decimal Worth { get; init; }
        public decimal? CostBasis { get; init; }
        public decimal? Gain { get; init; }
        public decimal? GainPercent { get; init; }
        public decimal WeightPercent { get; init; }

        /// <summary>Where the price sits in its 52-week range; null until the page has it</summary>
        public RangeModel? Range52 { get; init; }

        public List<HoldingAccountModel> Accounts { get; init; } = [];
    }

    public record ForeignHoldingModel(string Name, decimal Value, string Currency);

    public record InvestmentTotalsModel
    {
        public decimal Worth { get; init; }

        /// <summary>Rows counted in Worth (holdings and other holdings)</summary>
        public int Count { get; init; }

        public decimal? DayChange { get; init; }
        public decimal? DayChangePercent { get; init; }

        /// <summary>Holdings that moved today but have no live price, so aren't in DayChange</summary>
        public List<string> DayLeavesOut { get; init; } = [];

        public decimal? SpyChangePercent { get; init; }

        /// <summary>DayChangePercent minus SpyChangePercent, in percentage points</summary>
        public decimal? VersusSpyPoints { get; init; }

        public decimal? Gain { get; init; }
        public decimal? GainPercent { get; init; }

        /// <summary>Holdings left out of Gain because what was paid for them isn't known</summary>
        public List<string> GainLeavesOut { get; init; } = [];

        /// <summary>Holdings in another currency, which can't be added to dollars</summary>
        public List<ForeignHoldingModel> LeftOutForeign { get; init; } = [];
    }

    public record InvestmentsModel
    {
        public MarketStateModel Market { get; init; } = null!;
        public DateTimeOffset? PricesAsOf { get; init; }
        public List<SharesAsOfModel> SharesAsOf { get; init; } = [];
        public InvestmentTotalsModel Totals { get; init; } = new();

        /// <summary>Holdings priced live, biggest first (the page re-sorts)</summary>
        public List<HoldingRowModel> Holdings { get; init; } = [];

        /// <summary>Cash and holdings counted at the bank's value</summary>
        public List<HoldingRowModel> Other { get; init; } = [];

        /// <summary>Parts still being fetched: "quotes"</summary>
        public List<string> Pending { get; init; } = [];

        /// <summary>When to ask again for the pending parts</summary>
        public int? RetryAfterSeconds { get; init; }

        /// <summary>How often to refresh while the page is open; null while the market is closed</summary>
        public int? RefreshAfterSeconds { get; init; }

        /// <summary>True when the market data provider didn't answer, so some prices are older than they should be</summary>
        public bool ProviderDown { get; init; }
    }
}
