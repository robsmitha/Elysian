using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Invoices;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Shop;
using Elysian.Application.Features.Studio;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Payments;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Elysian.Tests.Invoices
{
    /// <summary>
    /// A shop's invoice: that it comes to what its cart would, that a card is only offered where one can be
    /// taken, that the platform's share adds up and goes back, that everything told of a payment at once
    /// records it once, and that nobody on a shop's site reads "client".
    /// </summary>
    public sealed partial class ShopInvoiceTests : IDisposable
    {
        private static readonly ElysianTenantInfo Petal = new() { Id = "tenant-1", Identifier = "petal", Name = "Petal Bakery", Platform = PlatformNames.Shop, PaymentsMode = PaymentsModes.Live };
        private static readonly ElysianTenantInfo Other = new() { Id = "tenant-2", Identifier = "other", Name = "Other Bakery", Platform = PlatformNames.Shop };

        private readonly TestHost host;
        private readonly ElysianContext site;
        private readonly IMultiTenantContextAccessor<ElysianTenantInfo> accessor;
        private readonly FakePaymentGateway gateway = new() { IsLive = true };
        private readonly List<OutgoingEmail> sent = [];
        private readonly Guid downtown = Guid.NewGuid();
        private readonly StudioContact customer;
        private readonly DateTimeOffset now = new(2026, 12, 30, 15, 0, 0, TimeSpan.Zero);
        private int feeBps;

        public ShopInvoiceTests()
        {
            host = new TestHost(clock: Clock());
            (site, accessor) = host.AsTenant(Petal);
            customer = new StudioContact { ContactId = Guid.NewGuid(), Name = "Ana Lima", Email = "ana@example.com", Status = StudioContactStatuses.Lead, Source = "manual" };
            site.StudioContacts.Add(customer);
            site.TenantDomains.Add(new TenantDomain { Host = "petal.example.com", Kind = TenantDomainKinds.Custom, Status = TenantDomainStatuses.Active, IsPrimary = true });
            site.TenantModules.Add(new TenantModule { TenantId = Petal.Id!, ModuleKey = ModuleNames.Shop, Status = TenantModuleStatus.Active });
            site.BusinessLocations.Add(new BusinessLocation { BusinessLocationId = downtown, Slug = "downtown", Name = "Downtown", TimeZone = "America/New_York" });
            site.ShopLocations.Add(new ShopLocation { ShopLocationId = Guid.NewGuid(), BusinessLocationId = downtown, TaxRate = 8.875m });
            site.PaymentAccounts.Add(new PaymentAccount { TenantId = Petal.Id!, StripeAccountId = "acct_1", CanTakePayments = true, IsLive = true });
            site.SaveChanges();
        }

        public void Dispose() => host.Dispose();

        // ---- The money

        public sealed record SumLine(int Quantity, long UnitAmount, bool Taxed);
        public sealed record SumCase(SumLine[] Lines, decimal TaxRate, long DiscountCents, long DeliveryCents, bool DeliveryTaxed, int FeeBps, long Subtotal, long Tax, long Total, long Fee);

        [Fact]
        public void An_invoice_comes_to_what_the_cart_does_to_the_cent()
        {
            var cases = JsonSerializer.Deserialize<SumCase[]>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Invoices", "shop-invoice-sums.json")), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.Equal(400, cases.Length);
            foreach (var one in cases)
            {
                var invoice = new Invoice
                {
                    TaxRate = one.TaxRate, DiscountCents = one.DiscountCents, DeliveryCents = one.DeliveryCents, DeliveryTaxed = one.DeliveryTaxed, PlatformFeeBps = one.FeeBps,
                    LinesJson = JsonSerializer.Serialize(one.Lines.Select(l => new InvoiceLineModel("x", l.Quantity, l.UnitAmount, l.Taxed))),
                };
                var cart = ShopQuoteCalculator.Sum([.. one.Lines.Select(l => new ShopPricedLine(l.UnitAmount, l.Quantity, l.Taxed))],
                    new ShopSumTerms(one.TaxRate, one.DeliveryCents, one.DeliveryTaxed, new ShopDiscountTerms(ShopDiscountKinds.Amount, one.DiscountCents), PlatformFeeBps: one.FeeBps));
                var sums = invoice.SumsOf();

                Assert.Equal((one.Subtotal, one.Tax, one.Total, one.Fee), (sums.Subtotal, sums.Tax, sums.Total, sums.Fee));
                Assert.Equal((cart.SubtotalCents, cart.TaxCents, cart.TotalCents, cart.PlatformFeeCents), (sums.Subtotal, sums.Tax, sums.Total, sums.Fee));

                // However it is split, the shares of the fee add up to it
                foreach (var count in new[] { 1, 2, 7, 12 })
                {
                    invoice.Total = sums.Total;
                    var payments = Enumerable.Range(0, count).Select(i => new InvoicePayment { Position = i, Amount = sums.Total / count + (i == 0 ? sums.Total % count : 0) }).ToList();
                    var shares = payments.Select(p => invoice.FeeFor(payments, p)).ToList();
                    Assert.Equal(sums.Fee, shares.Sum());
                    Assert.All(shares, s => Assert.True(s >= 0));
                }
            }
        }

        [Fact]
        public void A_photographers_invoice_adds_up_as_it_always_did_whatever_else_is_written_on_it()
        {
            var lines = """[{"Description":"Session","Quantity":1,"UnitAmount":45000},{"Description":"Prints","Quantity":3,"UnitAmount":2500}]""";
            var invoice = new Invoice { LinesJson = lines, TaxBasisPoints = 825, DiscountCents = 100, DeliveryCents = 900, PlatformFeeBps = 250 };

            Assert.Equal(new InvoiceSums(52500, 0, 0, 4331, 56831, 0), invoice.SumsOf());
            // Kept as it always was: a photographer's line says nothing of tax
            Assert.Equal(lines, JsonSerializer.Serialize(Elysian.Application.Features.Invoices.Invoices.LinesOf(invoice)));
        }

        // ---- Making one

        [Fact]
        public async Task A_draft_starts_at_the_first_locations_tax_and_keeps_what_is_typed()
        {
            var draft = await Create();
            Assert.Equal((8.875m, "Downtown", true), (draft.Shop!.TaxRate, draft.Shop.LocationName, draft.Shop.HasOrdering));
            Assert.Equal(new ShopInvoiceLocation(downtown, "Downtown", 8.875m), Assert.Single(draft.Shop.Locations!));

            var saved = await Update(draft.InvoiceId, new(7m, 1000, 1500, true, downtown,
                new("delivery", "2027-05-01", "14:00", "15:30", " 12  Mill Street ", null, "Albany", "NY", "12207")));

            // $80 taxed and $20 not, $10 off: $72 is taxed, and the $15 delivery with it
            Assert.Equal((10000L, 609L, 11109L), (saved.Subtotal, saved.Tax, saved.Total));
            Assert.Equal([true, false], saved.Lines.Select(l => l.Taxed));
            Assert.Equal("Saturday, May 1, 2:00 PM to 3:30 PM", saved.Shop!.WhenText);
            Assert.Equal(new ShopInvoiceWhen("delivery", "2027-05-01", "14:00", "15:30", "12 Mill Street", null, "Albany", "NY", "12207"), saved.Shop.When);
            Assert.Equal(new DateTimeOffset(2027, 5, 1, 18, 0, 0, TimeSpan.Zero), (await site.Invoices.AsNoTracking().SingleAsync()).ReadyFrom);

            // Not for a day any more: nothing of it is left behind
            saved = await Update(draft.InvoiceId, new(7m, 0, 0, false, downtown));
            Assert.Null(saved.Shop!.When);
            Assert.Null((await site.Invoices.AsNoTracking().SingleAsync()).AddressLine1);
        }

        [Fact]
        public async Task What_cant_be_is_said_beside_its_field()
        {
            var validator = new UpdateInvoiceCommandValidator();
            string? Says(ShopInvoiceTerms terms) => validator.Validate(new UpdateInvoiceCommand(Guid.NewGuid(), "A", null, [], [], Shop: terms)).Errors.SingleOrDefault()?.PropertyName;
            var when = new ShopInvoiceWhen("pickup", "2027-05-01", "14:00", "15:00");

            Assert.Null(Says(new(8.875m, 0, 0, false, downtown, when)));
            Assert.Equal("Shop.TaxRate", Says(new(25.5m)));
            Assert.Equal("Shop.TaxRate", Says(new(6.12345m)));
            Assert.Equal("Shop.DiscountCents", Says(new(0, -1)));
            Assert.Equal("Shop.DeliveryCents", Says(new(0, 0, -1)));
            Assert.Equal("Shop.LocationId", Says(new(When: when)));
            Assert.Equal("Shop.When.Method", Says(new(LocationId: downtown, When: when with { Method = "shipping" })));
            Assert.Equal("Shop.When.Day", Says(new(LocationId: downtown, When: when with { To = "14:00" })));
            Assert.Equal("Shop.When.Day", Says(new(LocationId: downtown, When: when with { Day = "May 1" })));
            Assert.Equal("Shop.When.AddressLine1", Says(new(LocationId: downtown, When: when with { Method = "delivery" })));

            var draft = await Create();
            var tooMuch = await Assert.ThrowsAsync<CustomValidationException>(() => Update(draft.InvoiceId, new(0, 10001)));
            Assert.Equal(ShopInvoices.DiscountTooMuch, tooMuch.Errors["Shop.DiscountCents"][0]);

            // Another site's location is no location here
            var (elsewhere, _) = host.AsTenant(Other);
            var theirs = Guid.NewGuid();
            elsewhere.BusinessLocations.Add(new BusinessLocation { BusinessLocationId = theirs, Slug = "x", Name = "Theirs", TimeZone = "America/New_York" });
            await elsewhere.SaveChangesAsync();
            Assert.Equal(ShopInvoices.NoLocation, (await Assert.ThrowsAsync<CustomValidationException>(() => Update(draft.InvoiceId, new(LocationId: theirs)))).Errors["Shop.LocationId"][0]);
        }

        [Fact]
        public async Task A_withdrawn_one_is_put_right_by_changing_its_copy()
        {
            var out_ = await Out(new(7m, 500, 0, false, downtown, new("pickup", "2027-05-01", "14:00", "15:00")));
            await new VoidInvoiceCommandHandler(site, Clock()).Handle(new VoidInvoiceCommand(out_.InvoiceId), default);

            var copy = await new CopyInvoiceCommandHandler(site).Handle(new CopyInvoiceCommand(out_.InvoiceId), default);

            Assert.Equal((2, InvoiceStatuses.Draft, out_.Total, 0L, null), (copy.Number, copy.Status, copy.Total, copy.Paid, copy.SentAt));
            Assert.Equal(out_.Lines, copy.Lines);
            Assert.Equal((out_.Shop!.When, 500L), (copy.Shop!.When, copy.Shop.DiscountCents));
            Assert.Equal(out_.Payments.Select(p => (p.DueOn, p.Amount)), copy.Payments.Select(p => (p.DueOn, p.Amount)));
            Assert.Empty(copy.Payments.Select(p => p.PaymentId).Intersect(out_.Payments.Select(p => p.PaymentId)));
        }

        // ---- Sending and paying

        [Fact]
        public async Task A_deposit_and_a_balance_are_each_paid_by_card_with_a_receipt_and_their_part_of_the_fee()
        {
            feeBps = 250;
            var out_ = await Out(new(0, 0, 0, false, downtown, new("pickup", "2027-05-01", "14:00", "15:00")), 3333, 6667);
            Assert.Equal(("ana@example.com", "Invoice 1 from Petal Bakery"), (sent[0].To, sent[0].Subject));
            Assert.Contains("It is for pickup at Downtown on Saturday, May 1, 2:00 PM to 3:00 PM.", sent[0].TextBody);
            Assert.Contains("https://petal.example.com/invoice#", sent[0].TextBody);
            var token = Token(sent[0]);
            // What the platform asks afterwards changes nothing already sent
            feeBps = 1000;

            var seen = await Open(token);
            Assert.Equal((true, 3333L, "Saturday, May 1, 2:00 PM to 3:00 PM"), (seen.PayOnline, seen.PayAmount, seen.Shop!.When));

            foreach (var (number, amount, fee) in new[] { (1, 3333, 83L), (2, 6667, 167L) })
            {
                var paying = await Pay(token);
                Assert.Equal(FakePaymentGateway.Url($"cs_test_{number}"), paying.Url);
                var made = gateway.Checkouts[^1];
                Assert.Equal(("acct_1", amount, fee, "Invoice 1 from Petal Bakery"), (made.AccountId, made.AmountCents, made.ApplicationFeeCents, made.Title));
                gateway.CheckoutStates[$"cs_test_{number}"] = CheckoutStatus.Paid;
                await Open(token);
            }

            var paid = await Open(token);
            Assert.Equal((InvoiceStatuses.Paid, 10000L, false), (paid.Status, paid.Paid, paid.PayOnline));
            Assert.Equal(2, sent.Count(e => e.Subject == "Receipt for invoice 1 from Petal Bakery"));
            Assert.DoesNotContain(sent, e => e.TextBody!.Contains("client", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public async Task A_shop_that_is_only_a_website_sends_invoices_and_records_payments_by_hand()
        {
            site.TenantModules.RemoveRange(await site.TenantModules.ToListAsync());
            await site.SaveChangesAsync();
            var out_ = await Out(new());
            Assert.Equal((InvoiceOnlineModes.Off, false), (out_.OnlinePayments, out_.Shop!.HasOrdering));
            var token = Token(sent[0]);

            Assert.False((await Open(token)).PayOnline);
            Assert.Null((await Pay(token)).Url);
            Assert.Empty(gateway.Checkouts);

            var recorded = await new RecordInvoicePaymentCommandHandler(site, Clock(), null, Online(site)).Handle(
                new RecordInvoicePaymentCommand(out_.InvoiceId, out_.Payments[0].PaymentId, true, InvoicePaymentMethods.Cash, null), default);
            Assert.Equal(InvoiceStatuses.Paid, recorded.Status);
        }

        [Fact]
        public async Task Told_of_one_payment_by_everything_at_once_it_is_recorded_once_with_one_receipt()
        {
            await Out(new());
            var token = Token(sent[0]);
            await Pay(token);
            gateway.CheckoutStates["cs_test_1"] = CheckoutStatus.Paid;
            sent.Clear();

            // While Stripe answers the first, the event's job asks as well and is done before it
            var (second, _) = host.AsTenant(Petal);
            var asked = false;
            gateway.BeforeAnswer = async () =>
            {
                if (!asked)
                {
                    asked = true;
                    await new SettleInvoicePaymentsCommandHandler(second, Online(second), gateway, NullLogger<SettleInvoicePaymentsCommandHandler>.Instance).Handle(new SettleInvoicePaymentsCommand(), default);
                }
            };
            var seen = await Open(token);

            Assert.Equal((InvoiceStatuses.Paid, 10000L), (seen.Status, seen.Paid));
            Assert.Single(sent, e => e.Subject.StartsWith("Receipt"));
            Assert.Single(sent, e => e.Subject.Contains("paid $100.00"));
        }

        [Fact]
        public async Task A_refund_made_in_stripe_gives_back_its_part_of_the_fee_and_one_that_couldnt_is_tried_again()
        {
            feeBps = 200;
            var out_ = await Out(new());
            await Pay(Token(sent[0]));
            gateway.CheckoutStates["cs_test_1"] = CheckoutStatus.Paid;
            await Open(Token(sent[0]));
            gateway.Refunds["pi_cs_test_1"] = 2500;

            gateway.FailFeeReturns = true;
            await Assert.ThrowsAsync<PaymentGatewayException>(() => new CheckInvoiceRefundsCommandHandler(Online(site)).Handle(new CheckInvoiceRefundsCommand(), default));
            Assert.Null((await site.InvoiceCheckouts.AsNoTracking().SingleAsync()).RefundedCents);

            gateway.FailFeeReturns = false;
            await new CheckInvoiceRefundsCommandHandler(Online(site)).Handle(new CheckInvoiceRefundsCommand(), default);
            await new CheckInvoiceRefundsCommandHandler(Online(site)).Handle(new CheckInvoiceRefundsCommand(), default);
            // A quarter of the payment, so a quarter of the $2.00
            Assert.Equal(("pi_cs_test_1", 50L), Assert.Single(gateway.FeeReturns));
            Assert.Equal(2500, (await new GetInvoiceQueryHandler(site).Handle(new GetInvoiceQuery(out_.InvoiceId), default)).Refunded);
        }

        [Fact]
        public async Task A_dispute_is_told_to_the_owner_once_and_shown_beside_the_payment()
        {
            var out_ = await Out(new());
            await Pay(Token(sent[0]));
            gateway.CheckoutStates["cs_test_1"] = CheckoutStatus.Paid;
            await Open(Token(sent[0]));
            sent.Clear();
            gateway.Disputes.Add(new PaymentDispute("dp_1", "pi_cs_test_1", 10000, "product_not_received", "needs_response", now.AddDays(10), now));
            gateway.Disputes.Add(new PaymentDispute("dp_2", "pi_somebody_elses", 500, "fraudulent", "needs_response", null, now));

            Assert.Equal((1, 1), await Online(site).CheckDisputesAsync(default));
            var told = Assert.Single(sent);
            Assert.Equal("A payment is being disputed: invoice 1", told.Subject);
            Assert.Contains("product not received", told.TextBody);
            Assert.Contains("The customer's bank", told.TextBody);

            gateway.Disputes[0] = gateway.Disputes[0] with { Status = "won" };
            Assert.Equal((1, 0), await Online(site).CheckDisputesAsync(default));
            Assert.Single(sent);
            Assert.Equal("won", (await new GetInvoiceQueryHandler(site).Handle(new GetInvoiceQuery(out_.InvoiceId), default)).Payments[0].Dispute);
        }

        [Fact]
        public async Task One_shops_link_opens_nothing_on_another()
        {
            await Out(new());
            var (elsewhere, theirs) = host.AsTenant(Other);
            await Assert.ThrowsAsync<NotFoundException>(() => new OpenClientInvoiceCommandHandler(elsewhere, theirs, Clock()).Handle(new OpenClientInvoiceCommand(Token(sent[0])), default));
        }

        [Fact]
        public void Shops_are_offered_the_two_reminders_about_payments_in_their_own_words()
        {
            foreach (var trigger in new[] { EmailTriggers.PaymentDue, EmailTriggers.PaymentLate })
            {
                Assert.Contains(StudioEmails.TriggersFor(PlatformNames.Shop), t => t.Key == trigger);
                Assert.DoesNotContain(StudioEmails.TriggersFor(PlatformNames.Stays), t => t.Key == trigger);
                var start = StudioEmails.DefaultsFor(PlatformNames.Shop).Single(d => d.Trigger == trigger);
                Assert.Contains("{{customer_name}}", start.Message);
                Assert.DoesNotContain("client", start.Message);
            }
        }

        // ---- Plumbing

        private static string Token(OutgoingEmail email) => email.TextBody![(email.TextBody.IndexOf("/invoice#", StringComparison.Ordinal) + 9)..][..43];

        private Task<InvoiceModel> Create() => new CreateInvoiceCommandHandler(site).Handle(new CreateInvoiceCommand(customer.ContactId, null, "Wedding cake"), default);

        /// <summary>$80 of taxed cake and $20 of untaxed candles</summary>
        private Task<InvoiceModel> Update(Guid id, ShopInvoiceTerms terms, params long[] payments) =>
            new UpdateInvoiceCommandHandler(site).Handle(new UpdateInvoiceCommand(id, "Wedding cake", null, [new("Cake", 1, 8000), new("Candles", 2, 1000, false)],
                [.. payments.Select((p, i) => new InvoicePaymentInput($"2027-0{i + 1}-15", p))], Shop: terms), default);

        private async Task<InvoiceModel> Out(ShopInvoiceTerms terms, params long[] payments)
        {
            var draft = await Create();
            var total = (await Update(draft.InvoiceId, terms)).Total;
            await Update(draft.InvoiceId, terms, payments.Length == 0 ? [total] : payments);
            return await new SendInvoiceCommandHandler(site, Emails(), Resend(), accessor, Clock(), null, Online(site), Options.Create(new ShopPlatformSettings { OrderFeeBps = feeBps }))
                .Handle(new SendInvoiceCommand(draft.InvoiceId), default);
        }

        private Task<ClientInvoiceModel> Open(string token) =>
            new OpenClientInvoiceCommandHandler(site, accessor, Clock(), Online(site)).Handle(new OpenClientInvoiceCommand(token), default);

        private Task<ClientInvoicePayModel> Pay(string token) =>
            new StartClientInvoicePaymentCommandHandler(site, Online(site), Connections(site), gateway, accessor, Clock(), NullLogger<StartClientInvoicePaymentCommandHandler>.Instance)
                .Handle(new StartClientInvoicePaymentCommand(token), default);

        private PaymentConnections Connections(ElysianContext context) =>
            new(context, gateway, Options.Create(new StripeSettings { SecretKey = "sk_test_placeholder", AdminAppUrl = "https://manage.example.com", Tenants = "*" }), accessor, Clock());

        private InvoicePayments Online(ElysianContext context) =>
            new(context, gateway, Connections(context), Emails(), Resend(), accessor, Clock(), NullLogger<InvoicePayments>.Instance, Orders(context));

        private static ITenantSettings<ResendSettings> Resend() => new FixedTenantSettings<ResendSettings>(new ResendSettings { ToEmailAddress = "owner@example.com" });

        private IEmailService Emails()
        {
            var emails = new Mock<IEmailService>();
            emails.Setup(e => e.SendAsync(It.IsAny<OutgoingEmail>(), It.IsAny<CancellationToken>())).Callback<OutgoingEmail, CancellationToken>((message, _) => sent.Add(message)).ReturnsAsync("id");
            return emails.Object;
        }

        private TimeProvider Clock()
        {
            var clock = new Mock<TimeProvider>();
            clock.Setup(c => c.GetUtcNow()).Returns(() => now);
            return clock.Object;
        }
    }
}
