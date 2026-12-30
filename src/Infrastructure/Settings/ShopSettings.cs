namespace Elysian.Infrastructure.Settings
{
    /// <summary>
    /// The platform's own terms for shops, set on the host and never by a site: what it takes of each order.
    /// It starts at nothing. (What a shop's owner chooses is kept with the shop: ShopSetting and ShopLocation.)
    /// </summary>
    public class ShopPlatformSettings
    {
        public const string SectionName = "ShopPlatform";

        /// <summary>
        /// The platform's share of an order's goods, in hundredths of a percent: 250 is 2.5%. Taken by Stripe
        /// as the order is paid, and given back in proportion when it is refunded. Not taken on tax, tips,
        /// delivery or shipping. 0 takes nothing.
        /// </summary>
        public int OrderFeeBps { get; set; }

        /// <summary>Never more than a tenth of an order, whatever is typed into a setting</summary>
        public int Fee => Math.Clamp(OrderFeeBps, 0, 1000);
    }
}
