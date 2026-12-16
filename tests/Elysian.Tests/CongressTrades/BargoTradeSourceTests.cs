using System.Net;
using System.Text;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure;
using Elysian.Infrastructure.Services.CongressTrades;
using Elysian.Tests.Investments;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elysian.Tests.CongressTrades
{
    /// <summary>
    /// Bargo's client as the host builds it: the key only in the header and only to Bargo, the fields that would
    /// judge a trade never read, and logs with counts only. The answers here are made up in Bargo's shape.
    /// </summary>
    public sealed class BargoTradeSourceTests : IDisposable
    {
        private const string Key = "bargo_0123456789abcdef0123456789abcdef01234567";

        private readonly StubHandler stub = new();
        private readonly LineLogger logs = new();
        private readonly ServiceProvider services;

        public BargoTradeSourceTests() => services = Build(Key);

        public void Dispose() => services.Dispose();

        private ServiceProvider Build(string? key, string? baseUrl = null)
        {
            var settings = new Dictionary<string, string?> { ["BargoSettings:ApiKey"] = key };
            if (baseUrl != null) settings["BargoSettings:BaseUrl"] = baseUrl;
            var collection = new ServiceCollection();
            collection.AddLogging(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
            collection.AddInvestmentFeatures(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
            collection.AddHttpClient(BargoTradeSource.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => stub);
            return collection.BuildServiceProvider();
        }

        private ICongressTradeSource Source(ServiceProvider? provider = null) => (provider ?? services).GetRequiredService<ICongressTradeSource>();

        private const string TwoTrades = """
            {"trades":[
              {"member":"Ada Q Example","member_slug":"ada-q-example","chamber":"house","state":"ZZ07","ticker":"exmp",
               "asset":"Example Corp Common Stock","type":"purchase","amount_low":1001,"amount_high":15000,"amount_range":"$1,001 - $15,000",
               "transaction_date":"2026-11-02","disclosure_date":"2026-11-20","est_price":12.5,"recent_price":20.1,"recent_price_date":"2026-12-10",
               "perf_pct":60.8,"realized_return_pct":null,"outcome":"winner","filing_portal":"https://example.com/portal"},
              {"member":"Bo Sample","member_slug":"bo-sample","chamber":"senate","state":"ZZ","ticker":"SMPL",
               "asset":"Sample Inc","type":"sale","amount_low":"15001","amount_high":"50000","amount_range":"$15,001 - $50,000",
               "transaction_date":"2026-10-30","disclosure_date":"2026-11-25"},
              {"member":"No Ticker","member_slug":"no-ticker","chamber":"house","state":"ZZ01","ticker":null,
               "type":"sale","transaction_date":"2026-10-30","disclosure_date":"2026-11-25"}
            ],"page":0,"limit":250,"count":3}
            """;

        [Fact]
        public async Task The_key_goes_only_in_the_header_and_the_address_asks_for_one_week_and_page()
        {
            stub.Respond(TwoTrades, headers: new() { ["X-RateLimit-Remaining"] = "97", ["X-RateLimit-Rows-Remaining"] = "900" });

            var result = await Source().GetTradesAsync(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 7), 2, default);

            var (uri, authorization) = stub.Requests.Single();
            Assert.Equal("https://www.bargo.ai/free-apis/congress/v1/trades?from=2026-11-01&to=2026-11-07&limit=250&page=2", uri);
            Assert.Equal($"Bearer {Key}", authorization);
            Assert.DoesNotContain(Key, uri);
            Assert.Equal(TradeSourceOutcome.Ok, result.Outcome);
            Assert.Equal(97, result.RequestsLeft);
            // Bargo's row count is from before this call's 3 rows
            Assert.Equal(897, result.RowsLeft);
            NothingLeaked();
        }

        [Fact]
        public async Task Only_the_reported_facts_are_read_and_a_row_without_a_ticker_is_left_out()
        {
            stub.Respond(TwoTrades);

            var result = await Source().GetTradesAsync(new DateOnly(2026, 10, 25), new DateOnly(2026, 10, 31), 0, default);

            Assert.Equal(1, result.Skipped);
            Assert.Equal(
            [
                new CongressTradeRow("Ada Q Example", "ada-q-example", "house", "ZZ", 7, "EXMP", "Example Corp Common Stock", "purchase",
                    1001, 15000, "$1,001 - $15,000", new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 20)),
                new CongressTradeRow("Bo Sample", "bo-sample", "senate", "ZZ", null, "SMPL", "Sample Inc", "sale",
                    15001, 50000, "$15,001 - $50,000", new DateOnly(2026, 10, 30), new DateOnly(2026, 11, 25)),
            ], result.Rows);
        }

        [Fact]
        public async Task An_exact_amount_with_cents_keeps_its_text_and_a_row_in_an_odd_shape_is_skipped_not_the_week()
        {
            // The week of Oct 15-21, 2026 had a sale reported to the cent, which stopped every run after it
            stub.Respond("""
                {"trades":[
                  {"member":"Ada Q Example","member_slug":"ada-q-example","chamber":"house","state":"ZZ07","ticker":"EXMP","asset":"Example Corp",
                   "type":"sale","amount_low":512.37,"amount_high":512.37,"amount_range":"$512.37 - $512.37",
                   "transaction_date":"2026-10-16","disclosure_date":"2026-11-20","est_price":12.5},
                  {"member":"Bo Sample","member_slug":"bo-sample","chamber":"senate","state":"ZZ","ticker":{"symbol":"SMPL"},
                   "type":"sale","amount_low":1001,"amount_high":15000,"transaction_date":"2026-10-17","disclosure_date":"2026-11-25"},
                  "not a trade",
                  {"member":"Cy Example","member_slug":"cy-example","chamber":"house","state":"ZZ01","ticker":"SMPL","asset":"Sample Inc",
                   "type":"purchase","amount_low":1001.0,"amount_high":15000,"amount_range":"$1,001 - $15,000",
                   "transaction_date":"2026-10-18","disclosure_date":"2026-11-25"}
                ],"page":0,"limit":250,"count":4}
                """);

            var result = await Source().GetTradesAsync(new DateOnly(2026, 10, 15), new DateOnly(2026, 10, 21), 0, default);

            Assert.Equal(TradeSourceOutcome.Ok, result.Outcome);
            Assert.Equal(2, result.Skipped);
            Assert.Equal(
            [
                new CongressTradeRow("Ada Q Example", "ada-q-example", "house", "ZZ", 7, "EXMP", "Example Corp", "sale",
                    null, null, "$512.37 - $512.37", new DateOnly(2026, 10, 16), new DateOnly(2026, 11, 20)),
                new CongressTradeRow("Cy Example", "cy-example", "house", "ZZ", 1, "SMPL", "Sample Inc", "purchase",
                    1001, 15000, "$1,001 - $15,000", new DateOnly(2026, 10, 18), new DateOnly(2026, 11, 25)),
            ], result.Rows);
            Assert.Contains(logs.Lines, l => l.Contains("with 2 rows (2 skipped)"));
            NothingLeaked();
        }

        [Theory]
        [InlineData("1001", "15000", 1001L, 15000L)]
        [InlineData("512.37", "512.37", null, null)]
        [InlineData("1001", "15000.50", null, null)]
        [InlineData("-5", "10", null, null)]
        [InlineData(null, "1000000", null, 1000000L)]
        [InlineData(null, null, null, null)]
        public void A_ranges_ends_are_whole_dollars_or_not_kept(string? low, string? high, long? keptLow, long? keptHigh) =>
            Assert.Equal((keptLow, keptHigh), BargoTradeSource.Ends(low == null ? null : decimal.Parse(low, System.Globalization.CultureInfo.InvariantCulture),
                high == null ? null : decimal.Parse(high, System.Globalization.CultureInfo.InvariantCulture)));

        [Fact]
        public void The_client_has_no_place_for_prices_performance_or_outcome()
        {
            var read = typeof(BargoTrade).GetProperties().Select(p => p.Name.ToLowerInvariant()).ToList();
            var kept = typeof(CongressTradeRow).GetProperties().Select(p => p.Name.ToLowerInvariant()).ToList();
            var saved = typeof(Domain.Data.CongressTrade).GetProperties().Select(p => p.Name.ToLowerInvariant()).ToList();
            foreach (var word in new[] { "price", "perf", "return", "outcome", "portal", "gain" })
            {
                Assert.DoesNotContain(read, p => p.Contains(word));
                Assert.DoesNotContain(kept, p => p.Contains(word));
                Assert.DoesNotContain(saved, p => p.Contains(word));
            }
        }

        [Theory]
        [InlineData("CA11", "CA", 11)]
        [InlineData("WY00", "WY", 0)]
        [InlineData("al", "AL", null)]
        [InlineData("ZZ7", "ZZ", 7)]
        public void A_seat_is_a_state_and_perhaps_a_district(string seat, string state, int? district) =>
            Assert.Equal((state, district), BargoTradeSource.Seat(seat));

        [Theory]
        [InlineData("")]
        [InlineData("1A")]
        [InlineData("CAX")]
        public void A_seat_that_isnt_one_is_refused(string seat) => Assert.Null(BargoTradeSource.Seat(seat).State);

        [Fact]
        public async Task A_429_says_the_allowance_is_used_up_and_how_long_to_wait()
        {
            stub.Respond("""{"error":"Daily row limit reached"}""", HttpStatusCode.TooManyRequests, retryAfter: 3600);

            var result = await Source().GetTradesAsync(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 7), 0, default);

            Assert.Equal(TradeSourceOutcome.RateLimited, result.Outcome);
            Assert.Equal(TimeSpan.FromHours(1), result.RetryAfter);
            NothingLeaked();
        }

        [Fact]
        public async Task A_page_past_the_cap_is_told_apart_from_a_refused_key()
        {
            stub.Respond("""{"error":"Pagination capped at 1000 rows for this query."}""", HttpStatusCode.BadRequest);
            Assert.Equal(TradeSourceOutcome.TooDeep, (await Source().GetTradesAsync(default, default, 4, default)).Outcome);

            stub.Respond("""{"error":"Invalid token"}""", HttpStatusCode.Unauthorized);
            Assert.Equal(TradeSourceOutcome.Refused, (await Source().GetTradesAsync(default, default, 0, default)).Outcome);

            stub.Respond("oops", HttpStatusCode.BadGateway);
            Assert.Equal(TradeSourceOutcome.Failed, (await Source().GetTradesAsync(default, default, 0, default)).Outcome);
            NothingLeaked();
        }

        [Fact]
        public async Task The_key_is_never_sent_anywhere_but_Bargo()
        {
            using var elsewhere = Build(Key, "https://bargo.example.com/v1/");

            var result = await Source(elsewhere).GetTradesAsync(default, default, 0, default);

            Assert.Equal(TradeSourceOutcome.Refused, result.Outcome);
            Assert.Empty(stub.Requests);
            NothingLeaked();
        }

        [Fact]
        public async Task Plain_http_gets_no_key()
        {
            using var plain = Build(Key, "http://www.bargo.ai/free-apis/congress/v1/");

            Assert.Equal(TradeSourceOutcome.Refused, (await Source(plain).GetTradesAsync(default, default, 0, default)).Outcome);
            Assert.Empty(stub.Requests);
        }

        [Fact]
        public async Task Without_a_key_nothing_is_asked()
        {
            using var keyless = Build(null);

            Assert.Equal(TradeSourceOutcome.Refused, (await Source(keyless).GetTradesAsync(default, default, 0, default)).Outcome);
            Assert.Empty(stub.Requests);
        }

        [Fact]
        public async Task A_key_already_in_the_address_is_refused()
        {
            var handler = new BargoKeyHandler(Microsoft.Extensions.Options.Options.Create(new Infrastructure.Settings.BargoSettings { ApiKey = Key }))
            {
                InnerHandler = stub,
            };
            using var client = new HttpClient(handler);

            await Assert.ThrowsAsync<BargoKeyException>(() => client.GetAsync("https://www.bargo.ai/free-apis/congress/v1/trades?token=abc"));
            Assert.Empty(stub.Requests);
        }

        private void NothingLeaked() => Assert.All(logs.Lines, line =>
        {
            Assert.DoesNotContain(Key, line);
            Assert.DoesNotContain("bargo.ai", line);
            Assert.DoesNotContain("Example", line);
            Assert.DoesNotContain("EXMP", line, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Daily row limit", line);
        });

        private sealed class StubHandler : HttpMessageHandler
        {
            private (string Body, HttpStatusCode Status, Dictionary<string, string>? Headers, int? RetryAfter) next = ("{}", HttpStatusCode.OK, null, null);

            public List<(string Uri, string? Authorization)> Requests { get; } = [];

            public void Respond(string body, HttpStatusCode status = HttpStatusCode.OK, Dictionary<string, string>? headers = null, int? retryAfter = null) =>
                next = (body, status, headers, retryAfter);

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Requests.Add((request.RequestUri!.ToString(), request.Headers.Authorization?.ToString()));
                var response = new HttpResponseMessage(next.Status) { Content = new StringContent(next.Body, Encoding.UTF8, "application/json") };
                foreach (var (name, value) in next.Headers ?? []) response.Headers.Add(name, value);
                if (next.RetryAfter is int seconds) response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
                return Task.FromResult(response);
            }
        }
    }
}
