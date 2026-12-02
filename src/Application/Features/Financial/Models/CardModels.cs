using System.Text.Json.Serialization;
using Elysian.Domain.Constants;

namespace Elysian.Application.Features.Financial.Models
{
    public record CardUseModel(string Name, decimal Amount, int Count);

    /// <summary>One card's month: what was charged, what interest cost, what was paid, and how far the balance moved</summary>
    public record CardFlowLineModel(
        int FinancialAccountId,
        string Name,
        /// <summary>"Bank of Testing ••2210"</summary>
        string? Detail,
        [property: JsonConverter(typeof(JsonStringEnumConverter))] CardJob? Job,
        decimal Balance,
        /// <summary>The balance at the start of the month, rebuilt from posted transactions</summary>
        decimal StartBalance,
        decimal Charges,
        int ChargeCount,
        decimal Interest,
        decimal Payments,
        /// <summary>A balance moved onto this card from another one</summary>
        decimal TransferredIn,
        /// <summary>Positive: more is owed than at the start of the month</summary>
        decimal Change,
        /// <summary>"charges_on_paying_down", "carried_a_balance": what doesn't fit the card's job</summary>
        List<string> Flags,
        List<CardUseModel> TopCategories,
        List<CardUseModel> TopMerchants);

    /// <summary>Every card together: what was paid from outside the cards, and where it went</summary>
    public record CardFlowTotalsModel(
        DateOnly Month,
        decimal Charges,
        decimal Interest,
        decimal Payments,
        decimal TransferredIn,
        /// <summary>Payments less balances that only moved between cards</summary>
        decimal Paid,
        /// <summary>Paid − charges − interest: what actually came off the debt. Negative when the debt grew.</summary>
        decimal Paydown,
        decimal Change);

    public record CardFlowModel(
        DateOnly Month,
        /// <summary>True while the month is still running</summary>
        bool IsPartial,
        List<CardFlowLineModel> Cards,
        CardFlowTotalsModel Totals,
        /// <summary>The months before this one, oldest first</summary>
        List<CardFlowTotalsModel> History,
        DateTimeOffset? AsOf);
}
