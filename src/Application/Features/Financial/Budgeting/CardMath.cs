using Elysian.Domain.Constants;

namespace Elysian.Application.Features.Financial.Budgeting
{
    /// <summary>A posted transaction on a credit card. Amount is positive for money owed going up, as the bank reports it.</summary>
    public record CardTransaction(DateOnly Date, decimal Amount, Treatment Treatment, string? PfcPrimary, string? PfcDetailed, string Name);

    /// <summary>
    /// What happened on a card over a period, in the four parts that explain its balance:
    /// charges (net of refunds), interest and fees, payments, and balances moved in from another card.
    /// </summary>
    public record CardFlow(decimal Charges, decimal Interest, decimal Payments, decimal TransferredIn, int ChargeCount)
    {
        /// <summary>How much the balance moved: positive means more is owed</summary>
        public decimal Change => Charges + Interest + TransferredIn - Payments;

        public static CardFlow operator +(CardFlow a, CardFlow b) =>
            new(a.Charges + b.Charges, a.Interest + b.Interest, a.Payments + b.Payments, a.TransferredIn + b.TransferredIn, a.ChargeCount + b.ChargeCount);

        public static readonly CardFlow None = new(0, 0, 0, 0, 0);
    }

    /// <summary>
    /// Where the money paid to cards went (docs/agent-first-plan.md, "Did my debt actually go down?"). Paid is what came
    /// from outside the cards: payments less balances that only moved from one card to another. It covered the period's
    /// new charges and interest first; what's left is the real paydown, which is negative when the debt grew.
    /// </summary>
    public record PaymentSplit(decimal Paid, decimal CoveredCharges, decimal Interest, decimal Paydown);

    public static class CardMath
    {
        /// <summary>Interest and card fees: a cost of carrying the balance, not something bought</summary>
        public static bool IsInterest(CardTransaction t) =>
            t.Amount > 0 && t.Treatment is not (Treatment.CardPayment or Treatment.Transfer)
            && (t.PfcPrimary == "BANK_FEES" || t.Name.Contains("interest charge", StringComparison.OrdinalIgnoreCase));

        /// <summary>A payment or a balance moving between accounts, in either direction</summary>
        private static bool IsMovement(CardTransaction t) => t.Treatment is Treatment.CardPayment or Treatment.Transfer;

        public static CardFlow Flow(IEnumerable<CardTransaction> transactions)
        {
            decimal charges = 0, interest = 0, payments = 0, transferredIn = 0;
            var count = 0;
            foreach (var t in transactions)
            {
                if (IsMovement(t))
                {
                    if (t.Amount < 0) payments += -t.Amount; else transferredIn += t.Amount;
                }
                else if (IsInterest(t)) interest += t.Amount;
                else
                {
                    // Purchases, and refunds or credits that net against them
                    charges += t.Amount;
                    if (t.Amount > 0) count++;
                }
            }
            return new CardFlow(charges, interest, payments, transferredIn, count);
        }

        public static PaymentSplit Split(CardFlow total)
        {
            var paid = total.Payments - total.TransferredIn;
            return new PaymentSplit(paid, total.Charges, total.Interest, paid - total.Charges - total.Interest);
        }
    }
}
