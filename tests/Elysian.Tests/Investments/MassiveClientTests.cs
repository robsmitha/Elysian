using System.Net;
using System.Text;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure;
using Elysian.Infrastructure.Services.Market;
using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elysian.Tests.Investments
{
    /// <summary>Massive's client as the host builds it, on answers copied from the key check of Dec 15, 2026</summary>
    public sealed class MassiveClientTests : IDisposable
    {
        private const string Key = "test-massive-key-456";

        private readonly StubHandler stub = new();
        private readonly LineLogger logs = new();
        private readonly ServiceProvider services;

        public MassiveClientTests() => services = Build(Key);

        public void Dispose() => services.Dispose();

        private ServiceProvider Build(string? key, string? baseUrl = null)
        {
            var settings = new Dictionary<string, string?> { ["MassiveSettings:ApiKey"] = key };
            if (baseUrl != null) settings["MassiveSettings:BaseUrl"] = baseUrl;
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            var collection = new ServiceCollection();
            collection.AddLogging(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
            collection.AddInvestmentFeatures(configuration);
            collection.AddHttpClient(MassiveClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => stub);
            return collection.BuildServiceProvider();
        }

        private IMassiveClient Client(ServiceProvider? provider = null) => (provider ?? services).GetRequiredService<IMassiveClient>();

        [Fact]
        public void Massives_address_is_the_default()
        {
            Assert.Equal("https://api.massive.com/", new MassiveSettings().BaseUrl);
        }

        [Fact]
        public async Task Raw_daily_bars_are_asked_for_with_the_key_in_the_header_and_dated_by_their_UTC_day()
        {
            // AAPL's last three bars and one from two years back, as Massive sent them: 05:00 UTC then, 02:00 UTC now
            stub.Respond("""
                {"ticker":"AAPL","queryCount":4,"resultsCount":4,"adjusted":false,"results":[
                {"v":3.8480745008177e+07,"vw":350.9042,"o":350.985,"c":251.19,"h":351.72,"l":348.45,"t":1734325200000,"n":701028},
                {"v":40289250.989953,"vw":343.8198,"o":348.2,"c":341.43,"h":351.78,"l":340.87,"t":1796868000000,"n":729422},
                {"v":41328814.677095,"vw":339.6826,"o":341.42,"c":338.65,"h":342.3525,"l":338.15,"t":1796954400000,"n":620333},
                {"v":46800344.040006,"vw":334.3631,"o":339.725,"c":332.67,"h":340.46,"l":331.28,"t":1797213600000,"n":851140}],
                "status":"OK","request_id":"x"}
                """);

            var result = await Client().GetDailyBarsAsync("AAPL", new DateOnly(2024, 12, 15), new DateOnly(2026, 12, 15), default);

            Assert.Equal(MassiveOutcome.Ok, result.Outcome);
            Assert.Equal(
            [
                (new DateOnly(2024, 12, 16), 251.19m),
                (new DateOnly(2026, 12, 10), 341.43m),
                (new DateOnly(2026, 12, 11), 338.65m),
                (new DateOnly(2026, 12, 14), 332.67m),   // 9 PM on Dec 13 in New York
            ], result.Value!.Bars.Select(b => (b.Date, b.Close)));
            // Each comes with its open, high, low, volume (rounded to whole shares), volume-weighted price and trades
            Assert.Equal(new DailyBar(new DateOnly(2026, 12, 14), 332.67m, 339.725m, 340.46m, 331.28m, 46_800_344, 334.3631m, 851_140), result.Value.Bars[3]);
            Assert.Equal(40_289_251, result.Value.Bars[1].Volume);
            var request = Assert.Single(stub.Requests);
            Assert.Equal("https://api.massive.com/v2/aggs/ticker/AAPL/range/1/day/2024-12-15/2026-12-15?adjusted=false&sort=asc&limit=50000", request.Uri);
            Assert.Equal($"Bearer {Key}", request.Authorization);
            Assert.DoesNotContain("apikey", request.Uri, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task A_bar_that_lands_on_a_weekend_is_dropped_and_counted()
        {
            stub.Respond("""{"resultsCount":2,"results":[{"c":10,"t":1797213600000},{"c":11,"t":1797040800000}],"status":"OK"}""");

            var result = await Client().GetDailyBarsAsync("X", new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 15), default);

            Assert.Equal((1, 1), (result.Value!.Bars.Count, result.Value.WeekendBars));
        }

        [Fact]
        public async Task A_grouped_day_keeps_only_the_wanted_symbols_and_tells_T_from_t()
        {
            stub.Respond("""
                {"queryCount":4,"resultsCount":4,"adjusted":false,"results":[
                {"T":"AAPL","v":4.6800344040006e+07,"vw":334.3631,"o":339.725,"c":332.67,"h":340.46,"l":331.28,"t":1797296400000,"n":851140},
                {"T":"BRK.B","v":4.085338216468e+06,"vw":562.0973,"o":563,"c":561.38,"h":564.2932,"l":560.4957,"t":1797296400000,"n":106682},
                {"T":"ZZZZ","v":1,"c":2.5,"t":1797296400000},
                {"T":"SPY","v":5.1787555239528e+07,"c":697.43,"t":1797296400000}],"status":"OK","request_id":"x"}
                """);

            var result = await Client().GetGroupedDayAsync(new DateOnly(2026, 12, 14), new HashSet<string>(["AAPL", "BRK.B", "SPY"]), default);

            var day = new DateOnly(2026, 12, 14);
            Assert.Equal(4, result.Value!.Bars);
            Assert.Equal(new Dictionary<string, decimal> { ["AAPL"] = 332.67m, ["BRK.B"] = 561.38m, ["SPY"] = 697.43m },
                result.Value.Wanted.ToDictionary(b => b.Key, b => b.Value.Close));
            // The whole bar: volume comes in exponent form with a fraction of a share, and is rounded to whole shares
            Assert.Equal(new DailyBar(day, 332.67m, 339.725m, 340.46m, 331.28m, 46_800_344, 334.3631m, 851_140), result.Value.Wanted["AAPL"]);
            Assert.True(result.Value.Wanted["AAPL"].IsFull);
            // A bar with no open, high or low still gives its close, and isn't a whole bar
            Assert.Equal(new DailyBar(day, 697.43m, Volume: 51_787_555), result.Value.Wanted["SPY"]);
            Assert.False(result.Value.Wanted["SPY"].IsFull);
            // Every symbol is in the copy of the whole day, wanted or not
            Assert.Equal(["AAPL", "BRK.B", "ZZZZ", "SPY"], result.Value.All.Select(b => b.Symbol));
            Assert.Equal("https://api.massive.com/v2/aggs/grouped/locale/us/market/stocks/2026-12-14?adjusted=false", stub.Requests.Single().Uri);
        }

        [Theory]
        [InlineData("""{"c":10,"o":9.5,"h":10.5,"l":9,"v":1.2345e+07}""", 12_345_000L, true)]      // exponent form
        [InlineData("""{"c":10,"o":9.5,"h":10.5,"l":9,"v":12345678}""", 12_345_678L, true)]
        [InlineData("""{"c":10,"o":9.5,"h":10.5,"l":9,"v":0}""", 0L, true)]                        // a day nobody traded it is still a bar
        [InlineData("""{"c":10,"o":9.5,"h":10.5,"l":9,"v":-5}""", null, false)]                     // a volume that can't be: a close only
        [InlineData("""{"c":10,"o":9.5,"h":10.5,"l":9}""", null, false)]
        [InlineData("""{"c":10,"o":9.5,"h":9.8,"l":9,"v":100}""", 100L, false)]                    // the high is under the close: sent wrong
        [InlineData("""{"c":10,"o":9.5,"h":10.5,"l":9.7,"v":100}""", 100L, false)]                 // the low is over the open
        [InlineData("""{"c":10,"o":0,"h":10.5,"l":9,"v":100}""", 100L, false)]
        public void A_bar_is_whole_only_when_its_prices_and_volume_are_all_there_and_agree(string json, long? volume, bool whole)
        {
            var read = MassiveClient.Bar(System.Text.Json.JsonSerializer.Deserialize<Elysian.Domain.Responses.Massive.MassiveBar>(json, MassiveClient.Json)!,
                new DateOnly(2026, 12, 14))!;

            Assert.Equal(10m, read.Close);
            Assert.Equal(volume, read.Volume);
            Assert.Equal(whole, read.IsFull);
        }

        [Fact]
        public void A_bar_with_no_close_is_no_bar()
        {
            var bar = System.Text.Json.JsonSerializer.Deserialize<Elysian.Domain.Responses.Massive.MassiveBar>("""{"o":9.5,"h":10.5,"l":9,"v":100}""", MassiveClient.Json)!;

            Assert.Null(MassiveClient.Bar(bar, new DateOnly(2026, 12, 14)));
        }

        [Fact]
        public async Task A_day_asked_for_before_its_out_is_not_yet_and_any_other_403_is_a_refusal()
        {
            stub.Respond("""{"status":"NOT_AUTHORIZED","request_id":"x","message":"Attempted to request today's data before end of day. Please upgrade your plan at https://massive.com/pricing"}""", HttpStatusCode.Forbidden);
            Assert.Equal(MassiveOutcome.NotYet, (await Client().GetGroupedDayAsync(new DateOnly(2026, 12, 15), new HashSet<string>(), default)).Outcome);

            stub.Respond("""{"status":"NOT_AUTHORIZED","message":"You are not entitled to this data."}""", HttpStatusCode.Forbidden);
            Assert.Equal(MassiveOutcome.Refused, (await Client().GetGroupedDayAsync(new DateOnly(2026, 12, 15), new HashSet<string>(), default)).Outcome);
            Assert.Equal(MassiveOutcome.Refused, (await Client().GetDailyBarsAsync("AAPL", new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 15), default)).Outcome);
        }

        [Fact]
        public async Task Splits_and_dividends_are_asked_for_many_symbols_at_once()
        {
            stub.Respond("""
                {"status":"OK","request_id":"x","results":[
                {"id":"E88b","execution_date":"2020-08-31","split_from":1.0,"split_to":4.0,"ticker":"AAPL","adjustment_type":"forward_split","historical_adjustment_factor":0.25},
                {"id":"R1","execution_date":"2026-06-01","split_from":10.0,"split_to":1.0,"ticker":"xyz","adjustment_type":"reverse_split"}]}
                """);
            var splits = await Client().GetSplitsAsync(["AAPL", "BRK.B", "XYZ"], new DateOnly(2024, 12, 15), null, default);
            stub.Respond("""
                {"status":"OK","request_id":"x","results":[
                {"id":"Efc2","ticker":"AAPL","record_date":"2026-11-12","pay_date":"2026-11-16","declaration_date":"2026-11-02","ex_dividend_date":"2026-11-12","frequency":4,"cash_amount":0.27,"currency":"USD","distribution_type":"recurring","historical_adjustment_factor":0.999241,"split_adjusted_cash_amount":0.27},
                {"id":"E06d","ticker":"MSFT","record_date":"2027-02-18","pay_date":"2027-03-11","declaration_date":"2026-12-02","ex_dividend_date":"2027-02-18","frequency":4,"cash_amount":0.98,"currency":"USD","distribution_type":"recurring"}],
                "next_url":"https://api.massive.com/stocks/v1/dividends?cursor=abc"}
                """);
            var dividends = await Client().GetDividendsAsync(["AAPL", "MSFT"], new DateOnly(2026, 12, 8), null, default);
            stub.Respond("""{"status":"OK","results":[]}""");
            await Client().GetDividendsAsync(["AAPL", "MSFT"], new DateOnly(2026, 12, 8), dividends.Value!.Next, default);

            // The ratio as Massive gives it is kept too, for a split still to come (market briefings, Phase 6)
            Assert.Equal([new CorporateSplit("AAPL", new DateOnly(2020, 8, 31), 4m, 1m, 4m), new CorporateSplit("XYZ", new DateOnly(2026, 6, 1), 0.1m, 10m, 1m)],
                splits.Value!.Items);
            Assert.Equal(new CorporateDividend("Efc2", "AAPL", new DateOnly(2026, 11, 12), new DateOnly(2026, 11, 16), new DateOnly(2026, 11, 12),
                new DateOnly(2026, 11, 2), 0.27m, "USD", 4, "recurring"), dividends.Value.Items[0]);
            Assert.Equal(
            [
                "https://api.massive.com/stocks/v1/splits?ticker.any_of=AAPL,BRK.B,XYZ&execution_date.gte=2024-12-15&limit=1000",
                "https://api.massive.com/stocks/v1/dividends?ticker.any_of=AAPL,MSFT&ex_dividend_date.gte=2026-12-08&limit=1000",
                "https://api.massive.com/stocks/v1/dividends?cursor=abc",
            ], stub.Requests.Select(r => r.Uri));
            Assert.All(stub.Requests, r => Assert.Equal($"Bearer {Key}", r.Authorization));
        }

        [Fact]
        public async Task A_key_in_the_address_or_a_page_on_another_host_is_refused_and_nothing_is_sent()
        {
            var bars = await Client().GetDividendsAsync(["AAPL"], new DateOnly(2026, 12, 1), "https://api.massive.com/stocks/v1/dividends?cursor=a&apiKey=x", default);
            var elsewhere = await Client().GetDividendsAsync(["AAPL"], new DateOnly(2026, 12, 1), "https://evil.example.com/stocks/v1/dividends?cursor=a", default);
            var plain = await Client().GetDividendsAsync(["AAPL"], new DateOnly(2026, 12, 1), "http://api.massive.com/stocks/v1/dividends?cursor=a", default);

            Assert.Equal((MassiveOutcome.Refused, MassiveOutcome.Refused, MassiveOutcome.Refused), (bars.Outcome, elsewhere.Outcome, plain.Outcome));
            Assert.Empty(stub.Requests);
        }

        [Fact]
        public async Task Without_a_key_nothing_is_sent_and_the_call_is_refused()
        {
            using var keyless = Build(null);

            var result = await Client(keyless).GetDailyBarsAsync("AAPL", new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 15), default);

            Assert.Equal(MassiveOutcome.Refused, result.Outcome);
            Assert.Empty(stub.Requests);
        }

        [Fact]
        public async Task A_429_a_404_and_a_server_error_are_told_apart()
        {
            stub.Respond("""{"status":"ERROR","error":"You've exceeded the maximum requests per minute"}""", HttpStatusCode.TooManyRequests);
            Assert.Equal(MassiveOutcome.RateLimited, (await Client().GetDailyBarsAsync("AAPL", new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 15), default)).Outcome);
            stub.Respond("{}", HttpStatusCode.NotFound);
            Assert.Equal(MassiveOutcome.NotFound, (await Client().GetDailyBarsAsync("ZZZZ", new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 15), default)).Outcome);
            stub.Respond("oops", HttpStatusCode.BadGateway);
            Assert.Equal(MassiveOutcome.Failed, (await Client().GetDailyBarsAsync("AAPL", new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 15), default)).Outcome);
            stub.Respond("not json");
            Assert.Equal(MassiveOutcome.Failed, (await Client().GetDailyBarsAsync("AAPL", new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 15), default)).Outcome);
        }

        [Fact]
        public async Task No_log_line_names_a_symbol_holds_the_key_or_an_address()
        {
            stub.Respond("""{"resultsCount":0,"results":[],"status":"OK"}""");
            await Client().GetDailyBarsAsync("AAPL", new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 15), default);
            stub.Respond("oops", HttpStatusCode.InternalServerError);
            await Client().GetSplitsAsync(["NVDA", "VFIAX"], new DateOnly(2026, 12, 1), null, default);
            await Client().GetDividendsAsync(["NVDA"], new DateOnly(2026, 12, 1), "https://api.massive.com/x?apikey=leak", default);

            Assert.NotEmpty(logs.Lines);
            Assert.All(logs.Lines, line =>
            {
                Assert.DoesNotContain("AAPL", line);
                Assert.DoesNotContain("NVDA", line);
                Assert.DoesNotContain("VFIAX", line);
                Assert.DoesNotContain(Key, line);
                Assert.DoesNotContain("leak", line);
                Assert.DoesNotContain("api.massive.com", line);
            });
        }

        private sealed class StubHandler : HttpMessageHandler
        {
            private (string Body, HttpStatusCode Status) next = ("{}", HttpStatusCode.OK);

            public List<(string Uri, string? Authorization)> Requests { get; } = [];

            public void Respond(string body, HttpStatusCode status = HttpStatusCode.OK) => next = (body, status);

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Requests.Add((request.RequestUri!.ToString(), request.Headers.Authorization?.ToString()));
                return Task.FromResult(new HttpResponseMessage(next.Status) { Content = new StringContent(next.Body, Encoding.UTF8, "application/json") });
            }
        }
    }

    /// <summary>Every line logged, with any exception, for tests that check what a log says</summary>
    public sealed class LineLogger : ILoggerProvider, ILogger
    {
        public List<string> Lines { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines) Lines.Add(formatter(state, exception) + (exception == null ? "" : " " + exception));
        }

        public void Dispose() { }
    }
}
