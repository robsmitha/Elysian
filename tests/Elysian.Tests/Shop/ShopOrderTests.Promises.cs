using Elysian.Application.Exceptions;
using Elysian.Application.Features.Shop;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Elysian.Tests.Shop
{
    /// <summary>Selling what isn't on the shelf yet, sale prices in the cart, and telling the shop what is running low</summary>
    public partial class ShopOrderTests
    {
        private static readonly DateOnly Today = new(2026, 12, 24);

        /// <summary>The bouquet does this when it runs out, and there are so many</summary>
        private async Task WhenOut(string whenOut, int available, int? lead = null, DateOnly? day = null, int? most = null)
        {
            var item = await host.Context.ShopItems.SingleAsync(i => i.ShopItemId == bouquet);
            (item.WhenOut, item.LeadDays, item.AvailableOn, item.MostPastZero) = (whenOut, lead, day, most);
            (await host.Context.ShopStock.SingleAsync(s => s.ShopStockId == stockRow)).Available = available;
            await host.Context.SaveChangesAsync();
        }

        /// <summary>A day as an order says it: with its year only when that isn't the year the order was made, which the real clock stamps</summary>
        private static string Said(DateOnly day) => ShopPromises.Say(day, DateOnly.FromDateTime(DateTime.UtcNow));

        private async Task<int?> LeftNow() => (await host.OtherContext().ShopStock.SingleAsync(s => s.ShopStockId == stockRow)).Available;

        private ShopCatalogReader CatalogReader() => new(host.Context, new Mock<IPhotoStorage>().Object, host.TenantAccessor, clock: clock);

        [Fact]
        public async Task A_preorder_is_sold_past_nought_waits_for_its_day_and_says_so_everywhere()
        {
            var day = new DateOnly(2027, 1, 5);
            await WhenOut(ShopWhenOut.Preorder, 0, day: day);

            var quote = await Quote(Cart());

            Assert.True(quote.Ok);
            Assert.Equal((day, (DateOnly?)day, (bool?)true, (string?)null), (quote.ReadyFrom, quote.Lines[0].ReadyFrom, quote.Lines[0].Preorder, quote.Lines[0].Problem));
            // 5 January is a Tuesday: the first time offered is when they open that day
            Assert.Equal(new DateTimeOffset(2027, 1, 5, 9, 0, 0, TimeSpan.FromHours(-5)).ToUniversalTime(), quote.Windows[0].Start);

            // A page that didn't show the day is shown it, and nothing is made
            var window = quote.Windows[0].Start;
            var unsaid = await Place(Cart(window: window));
            Assert.Equal((ShopOrderOutcomes.Changed, ShopOrders.DayChanged), (unsaid.Outcome, unsaid.Message));
            Assert.Equal(day, unsaid.Quote!.ReadyFrom);
            Assert.Equal(0, await LeftNow());

            var placed = await Place(Cart(window: window) with { ExpectedReadyFrom = day });
            Assert.Equal(ShopOrderOutcomes.Pay, placed.Outcome);
            Assert.Equal(-2, await LeftNow());
            Pay();
            var mine = await Mine(placed.Token);
            Assert.Equal((Said(day), $"Preorder, ready from {Said(day)}"), (mine.ReadyFrom, mine.Lines[0].Waits));
            Assert.Equal(2, sent.Count);
            Assert.All(sent, m => Assert.Contains($"Preorder, ready from {Said(day)}", m.TextBody));
            Assert.All(sent, m => Assert.Contains($"Preorder, ready from {Said(day)}", m.HtmlBody));
            var row = Assert.Single((await Desk()).Orders);
            Assert.Equal(day, row.ReadyFrom);

            // Called off, everything goes back
            await CancelMine(placed.Token);
            Assert.Equal(0, await LeftNow());
        }

        [Fact]
        public async Task A_mixed_cart_waits_as_a_whole_and_what_is_on_the_shelf_is_promised_nothing()
        {
            await WhenOut(ShopWhenOut.Continue, 1, lead: 5);
            var one = await Quote(Cart(quantity: 1));
            Assert.Null(one.ReadyFrom);
            Assert.Null(one.Lines[0].ReadyFrom);

            // Two, and one is there: both wait. The card beside them is there, and goes with them.
            var both = await Quote(Cart(lines: [new ShopCartLineInput(bouquet, bouquetVariant, null, 2, null), new ShopCartLineInput(card, cardVariant, null, 1, null)]));
            Assert.Equal((Today.AddDays(5), (DateOnly?)Today.AddDays(5), (DateOnly?)null), (both.ReadyFrom, both.Lines[0].ReadyFrom, both.Lines[1].ReadyFrom));
            Assert.Null(both.Lines[0].Preorder);
            Assert.All(both.Windows, w => Assert.True(w.Start >= At(29, 0)));

            // Kept from an import with no number of days: sold, with nothing promised
            await WhenOut(ShopWhenOut.Continue, 0);
            var vague = await Quote(Cart());
            Assert.True(vague.Ok);
            Assert.Null(vague.ReadyFrom);
        }

        [Fact]
        public async Task There_can_be_a_most_to_take_and_a_day_that_has_come_sells_no_more_than_is_there()
        {
            await WhenOut(ShopWhenOut.Preorder, -3, day: Today.AddDays(9), most: 4);
            Assert.Equal("Only 1 left.", (await Quote(Cart())).Lines[0].Problem);
            Assert.True((await Quote(Cart(quantity: 1))).Ok);

            await WhenOut(ShopWhenOut.Preorder, -4, day: Today.AddDays(9), most: 4);
            Assert.Equal("Sold out.", (await Quote(Cart(quantity: 1))).Lines[0].Problem);

            // Today is the day: like anything else now, whether or not the job has said so
            await WhenOut(ShopWhenOut.Preorder, 0, day: Today);
            var quote = await Quote(Cart(quantity: 1));
            Assert.Equal("Sold out.", quote.Lines[0].Problem);
            Assert.Null(quote.ReadyFrom);
        }

        [Fact]
        public async Task Moving_the_day_leaves_orders_as_promised_until_the_customers_are_told_and_each_is_told_once()
        {
            var (day, later) = (new DateOnly(2027, 1, 5), new DateOnly(2027, 1, 20));
            await WhenOut(ShopWhenOut.Preorder, 0, day: day);
            var window = (await Quote(Cart())).Windows[0].Start;
            var placed = await Place(Cart(window: window) with { ExpectedReadyFrom = day });
            Pay();
            await Mine(placed.Token);
            sent.Clear();

            var moved = await new SaveShopItemWhenOutCommandHandler(host.Context, CatalogReader(), clock).Handle(new SaveShopItemWhenOutCommand(bouquet, ShopWhenOut.Preorder, AvailableOn: later), default);
            Assert.Equal(new ShopItemWaiting(1, 1), moved.RunningOut!.Waiting);
            Assert.Empty(sent);
            Assert.Equal(day, (await host.OtherContext().ShopOrders.SingleAsync()).ReadyFrom);

            Task<ShopWaitingTold> Tell() => new TellShopItemWaitingCommandHandler(host.Context, CatalogReader(), Payments(host.Context), Holds(host.Context), clock)
                .Handle(new TellShopItemWaitingCommand(bouquet), default);
            var told = await Tell();
            Assert.Equal((1, 0, 0), (told.Told, told.Failed, told.Left));
            Assert.Equal(new ShopItemWaiting(1, 0), told.Item.RunningOut!.Waiting);
            var mail = Assert.Single(sent);
            Assert.Equal("ana@example.com", mail.To);
            Assert.Contains($"ready from {Said(later)}", mail.TextBody);
            // The time chosen is before then, and how to cancel is always said
            Assert.Contains("is before then", mail.TextBody);
            Assert.Contains("cancel for a full refund", mail.TextBody);
            Assert.Equal(later, (await host.OtherContext().ShopOrders.SingleAsync()).ReadyFrom);

            Assert.Equal(0, (await Tell()).Told);
            Assert.Single(sent);
        }

        [Fact]
        public async Task A_sale_price_is_what_the_cart_charges_and_a_code_comes_off_it()
        {
            var item = await host.Context.ShopItems.SingleAsync(i => i.ShopItemId == bouquet);
            (item.SalePriceCents, item.SaleOn) = (3000, false);
            host.Context.ShopDiscounts.Add(new ShopDiscount { ShopDiscountId = Guid.NewGuid(), Code = "TEN", Kind = ShopDiscountKinds.Percent, Value = 10, IsActive = true });
            await host.Context.SaveChangesAsync();
            // A sale price that hasn't begun charges nothing less
            Assert.Equal(8000, (await Quote(Cart())).SubtotalCents);

            item.SaleOn = true;
            await host.Context.SaveChangesAsync();
            var quote = await Quote(Cart(code: "TEN"));
            Assert.Equal((3000L, (long?)4000L, 6000L, 600L), (quote.Lines[0].UnitCents, quote.Lines[0].WasCents, quote.SubtotalCents, quote.DiscountCents));
            // 7% of what is left after the code
            Assert.Equal((378L, 5778L), (quote.TaxCents, quote.TotalCents));

            // The price came down below the sale's: the lower one, and no sale
            item.PriceCents = 2500;
            await host.Context.SaveChangesAsync();
            Assert.Equal((2500L, (long?)null), ((await Quote(Cart())).Lines[0].UnitCents, (await Quote(Cart())).Lines[0].WasCents));
        }

        private Task<string> TellLow() => new TellShopLowStockCommandHandler(host.Context,
            new Elysian.Application.Features.Booking.BookingMailer(host.Context, email.Object, new FixedTenantSettings<BookingSettings>(bookingSettings),
                new FixedTenantSettings<ResendSettings>(new ResendSettings { ToEmailAddress = "owner@example.com" }),
                NullLogger<Elysian.Application.Features.Booking.BookingMailer>.Instance),
            Payments(host.Context), clock, NullLogger<TellShopLowStockCommandHandler>.Instance).Handle(new TellShopLowStockCommand(), default);

        [Fact]
        public async Task The_shop_is_told_what_has_begun_to_run_low_once_and_never_when_it_set_no_number()
        {
            await TellLow();
            Assert.Empty(sent);
            Assert.Equal(0, await host.Context.LowCountAsync(default));

            host.Context.ShopSettings.Add(new ShopSetting { ShopSettingId = Guid.NewGuid(), LowStockAt = 3 });
            await host.Context.SaveChangesAsync();
            Assert.Equal(1, await host.Context.LowCountAsync(default));
            Assert.Equal([bouquet], await host.Context.LowItemsAsync(default));
            await TellLow();
            var mail = Assert.Single(sent);
            Assert.Equal(("owner@example.com", "Running low: Garden bouquet"), (mail.To, mail.Subject));
            Assert.Contains("Garden bouquet: 3 left", mail.TextBody);

            // The same day, and the next with nothing new: silence
            await TellLow();
            clock.Now = clock.Now.AddDays(1);
            await TellLow();
            Assert.Single(sent);

            // More came in and it ran down again: that is news
            var row = await host.Context.ShopStock.SingleAsync(s => s.ShopStockId == stockRow);
            row.Available = 20;
            await host.Context.SaveChangesAsync();
            clock.Now = clock.Now.AddDays(1);
            await TellLow();
            row.Available = 2;
            await host.Context.SaveChangesAsync();
            await TellLow();
            Assert.Equal(2, sent.Count);

            // Its own number is what counts, when it has one
            (await host.Context.ShopItems.SingleAsync(i => i.ShopItemId == bouquet)).LowStockAt = 1;
            await host.Context.SaveChangesAsync();
            Assert.Equal(0, await host.Context.LowCountAsync(default));
        }

        [Fact]
        public async Task An_email_about_low_stock_that_couldnt_be_sent_is_tried_again()
        {
            host.Context.ShopSettings.Add(new ShopSetting { ShopSettingId = Guid.NewGuid(), LowStockAt = 3 });
            await host.Context.SaveChangesAsync();
            email.Setup(e => e.SendAsync(It.IsAny<OutgoingEmail>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("down"));
            Assert.Equal("couldn't be sent", await TellLow());
            Assert.Null((await host.OtherContext().ShopStock.SingleAsync(s => s.ShopStockId == stockRow)).LowToldAt);
            Assert.Null((await host.OtherContext().ShopSettings.SingleAsync()).LowStockToldOn);
        }

        private Task<ShopItemNowModel> Now(Guid id) => new GetShopItemNowQueryHandler(host.OtherContext(), clock).Handle(new GetShopItemNowQuery(id), default);

        [Fact]
        public async Task An_items_page_is_told_when_it_is_ready_and_how_few_are_left_only_when_the_shop_says_so()
        {
            Assert.Empty((await Now(bouquet)).Variants);
            Assert.Empty((await Now(card)).Variants);
            await Assert.ThrowsAsync<NotFoundException>(() => Now(Guid.NewGuid()));

            var setting = new ShopSetting { ShopSettingId = Guid.NewGuid(), LowStockAt = 3 };
            host.Context.ShopSettings.Add(setting);
            await host.Context.SaveChangesAsync();
            // Low, and the shop hasn't chosen to say it: the number isn't told
            Assert.Empty((await Now(bouquet)).Variants);
            setting.ShowFewLeft = true;
            await host.Context.SaveChangesAsync();
            Assert.Equal(new ShopVariantNow(bouquetVariant) { Left = 3 }, Assert.Single((await Now(bouquet)).Variants));

            await WhenOut(ShopWhenOut.Preorder, 0, day: Today.AddDays(9));
            Assert.Equal(new ShopVariantNow(bouquetVariant) { ReadyFrom = Today.AddDays(9), Preorder = true }, Assert.Single((await Now(bouquet)).Variants));
            await WhenOut(ShopWhenOut.Continue, 0, lead: 5);
            Assert.Equal(new ShopVariantNow(bouquetVariant) { ReadyFrom = Today.AddDays(5) }, Assert.Single((await Now(bouquet)).Variants));
            await WhenOut(ShopWhenOut.Stop, 0);
            Assert.Equal(new ShopVariantNow(bouquetVariant) { SoldOut = true }, Assert.Single((await Now(bouquet)).Variants));
        }
    }
}
