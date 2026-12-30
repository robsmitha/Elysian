using Elysian.Application.Features.Invoices;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Shop;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Elysian.Tests.Invoices
{
    /// <summary>
    /// What only a real SQL Server can show of invoices: a payment told of by several things in the same moment
    /// is recorded once and its receipt sent once, and one site's are hidden from another by the database
    /// itself. Does nothing without ELYSIAN_TEST_SQL.
    /// </summary>
    public sealed class ShopInvoiceSqlTests : IDisposable
    {
        private static readonly ElysianTenantInfo Petal = new() { Id = "tenant-a", Identifier = "a", Name = "Petal", Platform = PlatformNames.Shop, PaymentsMode = PaymentsModes.Live };
        private static readonly ElysianTenantInfo Other = new() { Id = "tenant-b", Identifier = "b", Name = "Other", Platform = PlatformNames.Shop };

        private readonly SqlTestDatabase sql = new("InvoiceTest");
        private readonly FakePaymentGateway gateway = new() { IsLive = true };
        private readonly List<OutgoingEmail> sent = [];

        public void Dispose() => sql.Dispose();

        [Fact]
        public async Task A_payment_told_of_four_times_at_once_is_recorded_once()
        {
            if (!SqlTestDatabase.Available)
            {
                return;
            }
            var start = sql.Context(Petal);
            start.TenantDomains.Add(new TenantDomain { Host = "a.example.com", Kind = TenantDomainKinds.Custom, Status = TenantDomainStatuses.Active, IsPrimary = true });
            var place = Guid.NewGuid();
            start.BusinessLocations.Add(new BusinessLocation { BusinessLocationId = place, Slug = "downtown", Name = "Downtown", TimeZone = "America/New_York" });
            start.TenantModules.Add(new TenantModule { TenantId = Petal.Id!, ModuleKey = ModuleNames.Shop, Status = TenantModuleStatus.Active });
            for (var n = 1; n <= 5; n++)
            {
                var invoice = new Invoice
                {
                    InvoiceId = Guid.NewGuid(), Number = n, ContactId = Guid.NewGuid(), Title = "Cake", LinesJson = """[{"Description":"Cake","Quantity":1,"UnitAmount":1000}]""", Total = 1000,
                    TaxRate = 8.875m, Status = InvoiceStatuses.Sent, ClientName = "Ana Lima", ClientEmail = $"ana{n}@example.com", SentAt = DateTimeOffset.UtcNow,
                    BusinessLocationId = place, LocationName = "Downtown", TimeZone = "America/New_York", Method = "pickup", ReadyFrom = DateTimeOffset.UtcNow.AddDays(9),
                    ReadyTo = DateTimeOffset.UtcNow.AddDays(9).AddHours(1),
                };
                var payment = new InvoicePayment { PaymentId = Guid.NewGuid(), InvoiceId = invoice.InvoiceId, DueOn = new DateOnly(2027, 1, 1), Amount = 1000 };
                gateway.CheckoutStates[$"cs_{n}"] = CheckoutStatus.Paid;
                start.AddRange(invoice, payment, new InvoiceCheckout
                {
                    InvoiceCheckoutId = Guid.NewGuid(), InvoiceId = invoice.InvoiceId, PaymentId = payment.PaymentId, AmountCents = 1000, IsLive = true, StripeAccountId = "acct_1",
                    CheckoutSessionId = $"cs_{n}", Status = InvoiceCheckoutStatuses.Open, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
                });
            }
            await start.SaveChangesAsync();

            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => Settle(Petal))));

            Assert.Equal(5, sql.Scalar("SELECT COUNT(*) FROM [Invoice] WHERE [Status] = 'paid' AND [TaxRate] = 8.875", Petal.Id));
            Assert.Equal(5, sql.Scalar("SELECT COUNT(*) FROM [InvoicePayment] WHERE [Method] = 'online'", Petal.Id));
            Assert.Equal(5, sent.Count(e => e.Subject.StartsWith("Receipt")));
            // And each is on the order desk once, with a number of its own and none skipped
            Assert.Equal(5, sql.Scalar("SELECT COUNT(DISTINCT [InvoiceId]) FROM [ShopOrder] WHERE [Status] = 'new' AND [PaidCents] = 0", Petal.Id));
            Assert.Equal(5, sql.Scalar("SELECT COUNT(*) FROM [ShopOrder]", Petal.Id));
            Assert.Equal(1005, sql.Scalar("SELECT MAX([Number]) FROM [ShopOrder]", Petal.Id));
            Assert.Equal(5, sql.Scalar("SELECT COUNT(*) FROM [ShopOrderLine]", Petal.Id));
            Assert.Equal(0, sql.Scalar("SELECT COUNT(*) FROM [ShopOrder]", Other.Id));
            Assert.Equal(0, sql.Scalar("SELECT COUNT(*) FROM [Invoice]", Other.Id));
            Assert.Equal(0, sql.Scalar("SELECT COUNT(*) FROM [Invoice]", null));
        }

        private Task<string> Settle(ElysianTenantInfo tenant)
        {
            var context = sql.Context(tenant);
            var accessor = SqlTestDatabase.Accessor(tenant);
            var connections = new PaymentConnections(context, gateway, Options.Create(new StripeSettings { SecretKey = "sk_test_placeholder", Tenants = "*" }), accessor, TimeProvider.System);
            var emails = new Mock<IEmailService>();
            emails.Setup(e => e.SendAsync(It.IsAny<OutgoingEmail>(), It.IsAny<CancellationToken>())).Callback<OutgoingEmail, CancellationToken>((message, _) => { lock (sent) sent.Add(message); }).ReturnsAsync("id");
            var online = new InvoicePayments(context, gateway, connections, emails.Object, new FixedTenantSettings<ResendSettings>(new ResendSettings { ToEmailAddress = "owner@example.com" }),
                accessor, TimeProvider.System, NullLogger<InvoicePayments>.Instance,
                new InvoiceOrders(context, new ShopHolds(context, TimeProvider.System), TimeProvider.System, NullLogger<InvoiceOrders>.Instance));
            return new SettleInvoicePaymentsCommandHandler(context, online, gateway, NullLogger<SettleInvoicePaymentsCommandHandler>.Instance).Handle(new SettleInvoicePaymentsCommand(), default);
        }
    }
}
