using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Services;

namespace Elysian.Tests.Shop
{
    /// <summary>
    /// What Stripe is asked for when a shop's customer pays: the same hosted page every other payment uses,
    /// named for the order, with the platform's share on it only when there is one. And that adding the order
    /// changed nothing about a deposit's, an invoice's or a stay's.
    /// </summary>
    public class ShopStripeTests
    {
        private static readonly Guid Id = Guid.Parse("0b0e7c1e-8a4f-4d5c-9c2e-6f1a2b3c4d5e");
        private static readonly DateTimeOffset Expires = DateTimeOffset.Parse("2027-03-06T15:31:00Z");

        private static NewCheckout Checkout(string? purpose, int attempt = 0, long fee = 0, bool test = false) =>
            new("acct_1", Id, "petal", 4830, "Order 1042", "2 items for pickup", "ana@example.com", "https://petal.example.com/order?paid=1",
                "https://petal.example.com/order?cancelled=1", Expires, attempt, purpose, test, fee);

        [Fact]
        public void An_orders_checkout_is_named_for_the_order_and_asked_for_once_per_attempt()
        {
            Assert.Equal("order-0b0e7c1e8a4f4d5c9c2e6f1a2b3c4d5e-0", StripePaymentGateway.IdempotencyKey(Checkout(NewCheckout.OrderPurpose)));
            Assert.Equal("order-0b0e7c1e8a4f4d5c9c2e6f1a2b3c4d5e-3", StripePaymentGateway.IdempotencyKey(Checkout(NewCheckout.OrderPurpose, attempt: 3)));

            var options = StripePaymentGateway.CheckoutOptions(Checkout(NewCheckout.OrderPurpose));

            // The order's id is under a key of its own, so nothing that settles a booking, an invoice or a stay can take it for one of theirs
            Assert.Equal(new Dictionary<string, string> { ["tenant"] = "petal", ["order"] = Id.ToString() }, options.Metadata);
            Assert.Equal(options.Metadata, options.PaymentIntentData.Metadata);
            Assert.Equal(Id.ToString(), options.ClientReferenceId);

            // One line for the whole order, at the total the backend worked out: Stripe is never sent the cart
            var line = Assert.Single(options.LineItems);
            Assert.Equal((4830L, 1L, "Order 1042", "2 items for pickup"),
                (line.PriceData.UnitAmount!.Value, line.Quantity!.Value, line.PriceData.ProductData.Name, line.PriceData.ProductData.Description));

            // Stripe's own page, cards only (a bank payment can take days and held stock can't wait), until the hold runs out
            Assert.Equal("payment", options.Mode);
            Assert.Equal(["card"], options.AllowedPaymentMethodTypes);
            Assert.Equal(Expires.UtcDateTime, options.ExpiresAt);
            Assert.Equal(("https://petal.example.com/order?paid=1", "https://petal.example.com/order?cancelled=1"), (options.SuccessUrl, options.CancelUrl));
            Assert.Equal("ana@example.com", options.CustomerEmail);
        }

        [Fact]
        public void The_platforms_share_is_on_a_checkout_only_when_there_is_one()
        {
            // At 0% (how the platform starts) Stripe is told nothing about a fee: the whole amount is the shop's
            Assert.Null(StripePaymentGateway.CheckoutOptions(Checkout(NewCheckout.OrderPurpose)).PaymentIntentData.ApplicationFeeAmount);
            Assert.Equal(121, StripePaymentGateway.CheckoutOptions(Checkout(NewCheckout.OrderPurpose, fee: 121)).PaymentIntentData.ApplicationFeeAmount);
            // And never a negative one, whatever is worked out
            Assert.Null(StripePaymentGateway.CheckoutOptions(Checkout(NewCheckout.OrderPurpose, fee: -5)).PaymentIntentData.ApplicationFeeAmount);
        }

        [Fact]
        public void A_test_order_says_so_on_the_page_and_in_what_stripe_keeps()
        {
            var options = StripePaymentGateway.CheckoutOptions(Checkout(NewCheckout.OrderPurpose, test: true));

            Assert.Equal("true", options.Metadata["test"]);
            Assert.Equal(Id.ToString(), options.Metadata["order"]);
            var product = options.LineItems.Single().PriceData.ProductData;
            Assert.StartsWith(NewCheckout.TestPrefix, product.Name);
            Assert.StartsWith(NewCheckout.TestNote, product.Description);
        }

        [Theory]
        [InlineData(null, "booking", "deposit-0b0e7c1e8a4f4d5c9c2e6f1a2b3c4d5e", "deposit-0b0e7c1e8a4f4d5c9c2e6f1a2b3c4d5e-1")]
        [InlineData(NewCheckout.InvoicePurpose, "invoicePayment", "invoice-0b0e7c1e8a4f4d5c9c2e6f1a2b3c4d5e-0", "invoice-0b0e7c1e8a4f4d5c9c2e6f1a2b3c4d5e-1")]
        [InlineData(NewCheckout.StayPurpose, "stay", "stay-0b0e7c1e8a4f4d5c9c2e6f1a2b3c4d5e-0", "stay-0b0e7c1e8a4f4d5c9c2e6f1a2b3c4d5e-1")]
        public void A_deposit_an_invoice_and_a_stay_are_asked_for_exactly_as_they_were(string? purpose, string key, string first, string second)
        {
            Assert.Equal(first, StripePaymentGateway.IdempotencyKey(Checkout(purpose)));
            Assert.Equal(second, StripePaymentGateway.IdempotencyKey(Checkout(purpose, attempt: 1)));

            var options = StripePaymentGateway.CheckoutOptions(Checkout(purpose));

            Assert.Equal(new Dictionary<string, string> { ["tenant"] = "petal", [key] = Id.ToString() }, options.Metadata);
            Assert.Equal(options.Metadata, options.PaymentIntentData.Metadata);
            // None of them names a fee, so Stripe is told of none: the whole amount is the site's, as it always was
            Assert.Null(options.PaymentIntentData.ApplicationFeeAmount);
            Assert.Equal(("payment", 4830L), (options.Mode, options.LineItems.Single().PriceData.UnitAmount!.Value));
            Assert.Equal(["card"], options.AllowedPaymentMethodTypes);
        }

        [Fact]
        public void A_checkout_event_finds_its_site_from_what_this_platform_wrote_on_it_and_nothing_else_does()
        {
            const string paid = """{"type":"checkout.session.completed","data":{"object":{"metadata":{"tenant":"petal","order":"0b0e7c1e-8a4f-4d5c-9c2e-6f1a2b3c4d5e"}}}}""";

            Assert.Equal("petal", StripePaymentGateway.CheckoutTenant("checkout.session.completed", paid));
            // A dispute or a refund names no site in its body: it is found from the account it is about
            Assert.Null(StripePaymentGateway.CheckoutTenant("charge.dispute.created", paid));
            Assert.Null(StripePaymentGateway.CheckoutTenant("checkout.session.completed", "not json"));
        }
    }
}
