namespace Elysian.Domain.Platforms
{
    /// <summary>
    /// A module is a group of features a tenant either has or doesn't. Core features (site content, contact,
    /// users, products) belong to no module and are always available.
    /// </summary>
    public static class ModuleNames
    {
        public const string Photos = "photos";
        public const string Booking = "booking";
        public const string Instagram = "instagram";
        public const string Finance = "finance";
        public const string Assistant = "assistant";
        public const string Congress = "congress";
        public const string Code = "code";

        /// <summary>
        /// Live prices, news and earnings for what a person holds and watches. Market data comes from Finnhub on the
        /// platform's own key, whose free plan is for personal use, so only the personal platform may switch it on.
        /// </summary>
        public const string Investments = "investments";

        /// <summary>
        /// Client galleries: private galleries a photographer delivers to a client by link
        /// </summary>
        public const string Delivery = "delivery";

        /// <summary>
        /// Running the client side of the business: contacts and the inquiry inbox, and what is built on them
        /// </summary>
        public const string Studio = "studio";

        /// <summary>
        /// Short-term stays: properties an owner rents by the night, their calendars and prices, and the
        /// reservations guests make
        /// </summary>
        public const string Stays = "stays";

        /// <summary>
        /// A local business's own details: its locations, each with an address, a phone number, opening hours,
        /// closed dates and the area it serves
        /// </summary>
        public const string Business = "business";

        /// <summary>
        /// Selling online: a catalogue, a cart, checkout and orders. Whether an order is collected, delivered
        /// or shipped is a setting of the site, not a module. (Not <see cref="Delivery"/>, which is a
        /// photographer's client galleries.)
        /// </summary>
        public const string Shop = "shop";

        /// <summary>Services a customer books for a date and time and pays for as an order</summary>
        public const string Services = "services";

        public static readonly IReadOnlyList<string> All = [Photos, Booking, Instagram, Finance, Assistant, Congress, Code, Investments, Delivery, Studio, Stays,
            Business, Shop, Services];
    }
}
