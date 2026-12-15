using System.Net;
using System.Text;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure;
using Elysian.Infrastructure.Services.Market;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elysian.Tests.Investments
{
    /// <summary>Finnhub's client as the host builds it: the key goes in a header, and no log says what was asked about</summary>
    public sealed class FinnhubClientTests : IDisposable
    {
        private const string Key = "test-finnhub-key-123";

        private readonly StubHandler stub = new();
        private readonly ListLogger logs = new();
        private readonly ServiceProvider services;

        public FinnhubClientTests() => services = Build(Key);

        public void Dispose() => services.Dispose();

        private ServiceProvider Build(string? key)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["FinnhubSettings:BaseUrl"] = "https://finnhub.test/api/v1",
                ["FinnhubSettings:ApiKey"] = key,
            }).Build();
            var collection = new ServiceCollection();
            collection.AddLogging(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
            collection.AddInvestmentFeatures(configuration);
            collection.AddHttpClient(FinnhubClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => stub);
            return collection.BuildServiceProvider();
        }

        private IFinnhubClient Client(ServiceProvider? provider = null) => (provider ?? services).GetRequiredService<IFinnhubClient>();

        [Fact]
        public async Task The_key_goes_in_the_header_and_never_in_the_address()
        {
            stub.Respond("""{"c":332.67,"d":-5.98,"dp":-1.7658,"h":340.46,"l":331.28,"o":339.725,"pc":338.65,"t":1797282000}""");

            var result = await Client().GetQuoteAsync("AAPL", default);

            Assert.Equal(FinnhubOutcome.Ok, result.Outcome);
            Assert.Equal(332.67m, result.Value!.Current);
            Assert.Equal(338.65m, result.Value.PreviousClose);
            var request = Assert.Single(stub.Requests);
            Assert.Equal("https://finnhub.test/api/v1/quote?symbol=AAPL", request.Uri);
            Assert.Equal(Key, request.Token);
            Assert.DoesNotContain("token", request.Uri, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task Ranges_calendars_and_search_read_the_snapshots_answers_with_the_key_in_the_header()
        {
            stub.Respond("""{"metric":{"52WeekHigh":360.83,"52WeekHighDate":"2026-11-13","52WeekLow":243.42,"52WeekLowDate":"2026-01-20","52WeekPriceReturnDaily":21.8034,"marketCapitalization":4834420.76,"10DayAverageTradingVolume":38.08733},"metricType":"all","symbol":"AAPL"}""");

            var metric = await Client().GetMetricAsync("AAPL", default);
            stub.Respond("""{"earningsCalendar":[{"symbol":"AAPL","date":"2027-01-27","hour":"","quarter":1,"year":2027,"epsEstimate":2.9602,"epsActual":null,"revenueEstimate":159589200612,"revenueActual":null}]}""");
            var calendar = await Client().GetEarningsCalendarAsync("AAPL", new DateOnly(2026, 12, 7), new DateOnly(2027, 3, 14), default);
            stub.Respond("""{"count":1,"result":[{"description":"BERKSHIRE HATHAWAY INC-CL B","displaySymbol":"BRK.B","symbol":"BRK.B","type":"Common Stock"}]}""");
            var search = await Client().SearchAsync("berkshire b", default);

            Assert.Equal((360.83m, 243.42m, 21.8034m), (metric.Value!.Metric!.High52, metric.Value.Metric.Low52, metric.Value.Metric.Return52Weeks));
            Assert.Equal(("2027-01-27", 2.9602m), (calendar.Value!.EarningsCalendar[0].Date, calendar.Value.EarningsCalendar[0].EpsEstimate));
            Assert.Equal("BRK.B", search.Value!.Result[0].Symbol);
            Assert.Equal(
            [
                "https://finnhub.test/api/v1/stock/metric?symbol=AAPL&metric=all",
                "https://finnhub.test/api/v1/calendar/earnings?symbol=AAPL&from=2026-12-07&to=2027-03-14",
                "https://finnhub.test/api/v1/search?q=berkshire b&exchange=US",   // Uri.ToString shows the escaped space as one
            ], stub.Requests.Select(r => r.Uri));
            Assert.All(stub.Requests, r => Assert.Equal(Key, r.Token));
            Assert.DoesNotContain(logs.Lines, l => l.Contains("AAPL") || l.Contains("berkshire"));
        }

        [Fact]
        public async Task The_stock_page_and_news_calls_read_the_snapshots_answers_with_the_key_in_the_header()
        {
            var from = new DateOnly(2026, 9, 15);
            var to = new DateOnly(2026, 12, 14);
            stub.Respond("""{"ticker":"AAPL","name":"Apple Inc.","country":"US","exchange":"NASDAQ NMS - GLOBAL MARKET","finnhubIndustry":"Technology","weburl":"https://www.apple.com/"}""");
            var profile = await Client().GetProfileAsync("AAPL", default);
            stub.Respond("{}");
            var fund = await Client().GetProfileAsync("VTI", default);
            stub.Respond("""[{"symbol":"AAPL","estimate":2.0263,"actual":2.1,"period":"2026-09-30","surprise":0.0737,"surprisePercent":3.6372,"year":2026,"quarter":4}]""");
            var eps = await Client().GetEpsAsync("AAPL", default);
            stub.Respond("""[{"symbol":"AAPL","period":"2026-12-01","strongBuy":12,"buy":21,"hold":13,"sell":3,"strongSell":2}]""");
            var ratings = await Client().GetRecommendationsAsync("AAPL", default);
            stub.Respond("""{"data":[{"name":"Newstead Jennifer","share":18006,"change":-2398,"filingDate":"2026-12-10","transactionDate":"2026-12-08","transactionCode":"S","transactionPrice":350.37,"id":"0001140361-26-047716","symbol":"AAPL","source":"sec","isDerivative":false,"currency":""}]}""");
            var insiders = await Client().GetInsiderTradesAsync("AAPL", from, to, default);
            stub.Respond("""[{"category":"company","datetime":1797298411,"headline":"A headline","id":144612998,"image":"https://s.yimg.com/x.png","related":"AAPL","source":"Yahoo","summary":"A summary","url":"https://finnhub.io/api/news?id=7f01"}]""");
            var news = await Client().GetCompanyNewsAsync("AAPL", new DateOnly(2026, 12, 11), to, default);

            Assert.Equal(("Apple Inc.", "Technology"), (profile.Value!.Name, profile.Value.Industry));
            Assert.Null(fund.Value!.Name);
            Assert.Equal(("2026-09-30", 2.1m, 3.6372m), (eps.Value![0].Period, eps.Value[0].Actual, eps.Value[0].SurprisePercent));
            Assert.Equal((12, 21, 13, 3, 2), (ratings.Value![0].StrongBuy, ratings.Value[0].Buy, ratings.Value[0].Hold, ratings.Value[0].Sell, ratings.Value[0].StrongSell));
            Assert.Equal((-2398m, "S", false), (insiders.Value!.Data[0].Change, insiders.Value.Data[0].TransactionCode, insiders.Value.Data[0].IsDerivative));
            Assert.Equal((144612998L, 1797298411L, "AAPL"), (news.Value![0].Id, news.Value[0].Datetime, news.Value[0].Related));
            Assert.Equal(
            [
                "https://finnhub.test/api/v1/stock/profile2?symbol=AAPL",
                "https://finnhub.test/api/v1/stock/profile2?symbol=VTI",
                "https://finnhub.test/api/v1/stock/earnings?symbol=AAPL",
                "https://finnhub.test/api/v1/stock/recommendation?symbol=AAPL",
                "https://finnhub.test/api/v1/stock/insider-transactions?symbol=AAPL&from=2026-09-15&to=2026-12-14",
                "https://finnhub.test/api/v1/company-news?symbol=AAPL&from=2026-12-11&to=2026-12-14",
            ], stub.Requests.Select(r => r.Uri));
            Assert.All(stub.Requests, r => Assert.Equal(Key, r.Token));
            Assert.DoesNotContain(logs.Lines, l => l.Contains("AAPL") || l.Contains("VTI"));
        }

        [Fact]
        public async Task No_log_line_names_the_symbol_or_holds_the_key()
        {
            stub.Respond("""{"c":332.67,"pc":338.65,"t":1797282000}""");
            await Client().GetQuoteAsync("AAPL", default);
            stub.Respond("oops", HttpStatusCode.InternalServerError);
            await Client().GetQuoteAsync("NVDA", default);

            Assert.NotEmpty(logs.Lines);
            Assert.All(logs.Lines, line =>
            {
                Assert.DoesNotContain("AAPL", line);
                Assert.DoesNotContain("NVDA", line);
                Assert.DoesNotContain(Key, line);
                Assert.DoesNotContain("finnhub.test", line);
            });
        }

        [Fact]
        public async Task A_symbol_Finnhub_doesnt_have_reads_as_unknown()
        {
            stub.Respond("""{"c":0,"d":null,"dp":null,"h":0,"l":0,"o":0,"pc":0,"t":0}""");

            var result = await Client().GetQuoteAsync("ZZZZ", default);

            Assert.True(result.Value!.IsUnknown);
        }

        [Fact]
        public async Task A_429_says_how_long_to_wait()
        {
            stub.Respond("""{"error":"API limit reached"}""", HttpStatusCode.TooManyRequests, retryAfterSeconds: 37);

            var result = await Client().GetQuoteAsync("AAPL", default);

            Assert.Equal(FinnhubOutcome.RateLimited, result.Outcome);
            Assert.Equal(TimeSpan.FromSeconds(37), result.RetryAfter);
        }

        [Fact]
        public async Task A_refused_endpoint_and_a_server_error_are_told_apart()
        {
            stub.Respond("""{"error":"You don't have access to this resource."}""", HttpStatusCode.Forbidden);
            Assert.Equal(FinnhubOutcome.Refused, (await Client().GetMarketStatusAsync(default)).Outcome);

            stub.Respond("", HttpStatusCode.BadGateway);
            Assert.Equal(FinnhubOutcome.Failed, (await Client().GetMarketStatusAsync(default)).Outcome);
        }

        [Fact]
        public async Task The_market_status_reads_the_session_and_the_holiday()
        {
            stub.Respond("""{"exchange":"US","holiday":null,"isOpen":false,"session":"overnight","t":1797308175,"timezone":"America/New_York"}""");

            var status = (await Client().GetMarketStatusAsync(default)).Value!;

            Assert.False(status.IsOpen);
            Assert.Equal("overnight", status.Session);
            Assert.Null(status.Holiday);
            Assert.Equal("https://finnhub.test/api/v1/stock/market-status?exchange=US", stub.Requests.Single().Uri);
        }

        [Fact]
        public async Task Without_a_key_nothing_is_sent_and_the_call_fails_quietly()
        {
            using var keyless = Build(null);
            stub.Respond("{}");

            var result = await Client(keyless).GetQuoteAsync("AAPL", default);

            Assert.Equal(FinnhubOutcome.Failed, result.Outcome);
            Assert.Empty(stub.Requests);
        }

        private sealed class StubHandler : HttpMessageHandler
        {
            private (string Body, HttpStatusCode Status, int? RetryAfter) next = ("{}", HttpStatusCode.OK, null);

            public List<(string Uri, string? Token)> Requests { get; } = [];

            public void Respond(string body, HttpStatusCode status = HttpStatusCode.OK, int? retryAfterSeconds = null) =>
                next = (body, status, retryAfterSeconds);

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Requests.Add((request.RequestUri!.ToString(),
                    request.Headers.TryGetValues(FinnhubTokenHandler.HeaderName, out var values) ? values.Single() : null));
                var response = new HttpResponseMessage(next.Status) { Content = new StringContent(next.Body, Encoding.UTF8, "application/json") };
                if (next.RetryAfter is int seconds) response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
                return Task.FromResult(response);
            }
        }

        private sealed class ListLogger : ILoggerProvider, ILogger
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
}
