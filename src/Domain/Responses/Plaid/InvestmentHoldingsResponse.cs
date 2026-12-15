namespace Elysian.Domain.Responses.Plaid
{
    /// <summary>
    /// /investments/holdings/get: what each investment account holds right now, with the securities those holdings are
    /// of. A holding points at its security by <see cref="Holding.security_id"/>.
    /// </summary>
    public class InvestmentHoldingsResponse
    {
        public List<Account>? accounts { get; set; }
        public List<Holding>? holdings { get; set; }
        public List<Security>? securities { get; set; }
        public string? request_id { get; set; }

        public class Holding
        {
            public string account_id { get; set; }
            public string security_id { get; set; }
            /// <summary>The bank's price per unit, as of <see cref="institution_price_as_of"/> (often the last close)</summary>
            public double? institution_price { get; set; }
            /// <summary>yyyy-mm-dd, or null when the bank didn't say</summary>
            public string? institution_price_as_of { get; set; }
            /// <summary>What the holding is worth at that price</summary>
            public double? institution_value { get; set; }
            /// <summary>What was paid for it in total, when the bank reports it</summary>
            public double? cost_basis { get; set; }
            public double? quantity { get; set; }
            public string? iso_currency_code { get; set; }
        }

        public class Security
        {
            public string security_id { get; set; }
            public string? name { get; set; }
            /// <summary>Empty for cash and some funds and bonds</summary>
            public string? ticker_symbol { get; set; }
            /// <summary>cash, cryptocurrency, derivative, equity, etf, fixed income, loan, mutual fund, other</summary>
            public string? type { get; set; }
            public bool? is_cash_equivalent { get; set; }
            /// <summary>The previous session's closing price</summary>
            public double? close_price { get; set; }
            public string? close_price_as_of { get; set; }
            public string? iso_currency_code { get; set; }
        }
    }
}
