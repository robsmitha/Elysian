using System.Net;
using System.Text;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure;
using Elysian.Infrastructure.Services.Economy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elysian.Tests.Investments
{
    /// <summary>
    /// FRED's client as the host builds it. Its key goes in the URL, the one exception to the rule, so these check
    /// what keeps it contained: added last, only for FRED's address, never in a log, an exception or a result.
    /// </summary>
    public sealed class FredClientTests : IDisposable
    {
        private const string Key = "abcdef0123456789abcdef0123456789";

        private readonly StubHandler stub = new();
        private readonly LineLogger logs = new();
        private readonly ServiceProvider services;

        public FredClientTests() => services = Build(Key);

        public void Dispose() => services.Dispose();

        private ServiceProvider Build(string? key, string? baseUrl = null)
        {
            var settings = new Dictionary<string, string?> { ["FredSettings:ApiKey"] = key };
            if (baseUrl != null) settings["FredSettings:BaseUrl"] = baseUrl;
            var collection = new ServiceCollection();
            collection.AddLogging(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
            collection.AddInvestmentFeatures(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
            collection.AddHttpClient(FredClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => stub);
            return collection.BuildServiceProvider();
        }

        private IFredClient Client(ServiceProvider? provider = null) => (provider ?? services).GetRequiredService<IFredClient>();

        private void NothingLeaked()
        {
            Assert.All(logs.Lines, line =>
            {
                Assert.DoesNotContain(Key, line);
                Assert.DoesNotContain("api_key", line);
                Assert.DoesNotContain("stlouisfed", line);
            });
        }

        [Fact]
        public async Task The_key_is_added_last_by_the_handler_and_nothing_else_in_the_address_is_changed()
        {
            stub.Respond("""
                {"realtime_start":"2026-12-15","count":3,"offset":0,"limit":3,"observations":[
                {"realtime_start":"2026-12-15","realtime_end":"2026-12-15","date":"2026-12-11","value":"4.88"},
                {"realtime_start":"2026-12-15","realtime_end":"2026-12-15","date":"2026-12-10","value":"4.85"},
                {"realtime_start":"2026-12-15","realtime_end":"2026-12-15","date":"2026-12-09","value":"."}]}
                """);

            var result = await Client().GetObservationsAsync("DGS10", null, 3, default);

            Assert.Equal([new FredObservation(new DateOnly(2026, 12, 11), 4.88m), new FredObservation(new DateOnly(2026, 12, 10), 4.85m),
                new FredObservation(new DateOnly(2026, 12, 9), null)], result.Value);
            Assert.Equal($"https://api.stlouisfed.org/fred/series/observations?series_id=DGS10&sort_order=desc&limit=3&file_type=json&api_key={Key}",
                stub.Requests.Single());
            NothingLeaked();
        }

        [Fact]
        public async Task Inflation_is_asked_for_as_FREDs_change_from_a_year_before()
        {
            stub.Respond("""{"observations":[{"date":"2026-11-01","value":"3.73"},{"date":"2026-10-01","value":"."}]}""");

            var result = await Client().GetObservationsAsync("CPIAUCSL", "pc1", 15, default);

            Assert.Equal(3.73m, result.Value![0].Value);
            Assert.StartsWith("https://api.stlouisfed.org/fred/series/observations?series_id=CPIAUCSL&units=pc1&sort_order=desc&limit=15", stub.Requests.Single());
        }

        [Fact]
        public async Task Release_dates_come_a_page_at_a_time()
        {
            stub.Respond("""{"realtime_start":"2026-11-10","count":1156,"offset":0,"limit":1000,"release_dates":[{"release_id":10,"release_name":"Consumer Price Index","date":"2026-11-10"},{"release_id":50,"release_name":"Employment Situation","date":"2026-12-04"}]}""");

            var first = await Client().GetReleaseDatesAsync(new DateOnly(2026, 11, 10), new DateOnly(2026, 12, 15), false, 0, default);

            Assert.Equal([new FredReleaseDate(10, new DateOnly(2026, 11, 10)), new FredReleaseDate(50, new DateOnly(2026, 12, 4))], first.Value!.Items);
            Assert.Equal("2", first.Value.Next);
            Assert.StartsWith("https://api.stlouisfed.org/fred/releases/dates?realtime_start=2026-11-10&realtime_end=2026-12-15&include_release_dates_with_no_data=false&order_by=release_date&sort_order=asc&limit=1000&offset=0&file_type=json&api_key=",
                stub.Requests.Single());
        }

        [Fact]
        public async Task The_key_never_goes_to_any_other_address()
        {
            using var elsewhere = Build(Key, "https://example.com/fred/");
            using var plain = Build(Key, "http://api.stlouisfed.org/fred/");

            Assert.Equal(FredOutcome.Refused, (await Client(elsewhere).GetObservationsAsync("DGS10", null, 1, default)).Outcome);
            Assert.Equal(FredOutcome.Refused, (await Client(plain).GetObservationsAsync("DGS10", null, 1, default)).Outcome);
            Assert.Empty(stub.Requests);
            NothingLeaked();
        }

        [Fact]
        public async Task Without_a_key_nothing_is_sent()
        {
            using var keyless = Build(null);

            Assert.Equal(FredOutcome.Refused, (await Client(keyless).GetObservationsAsync("DGS10", null, 1, default)).Outcome);
            Assert.Empty(stub.Requests);
        }

        [Fact]
        public async Task FREDs_error_message_is_never_kept_or_logged()
        {
            stub.Respond($$"""{"error_code":400,"error_message":"Bad Request.  The value for variable api_key is not registered: {{Key}}"}""", HttpStatusCode.BadRequest);

            var result = await Client().GetObservationsAsync("DGS10", null, 1, default);

            Assert.Equal(new FredResult<IReadOnlyList<FredObservation>>(FredOutcome.Refused), result);
            Assert.DoesNotContain(Key, result.ToString());
            NothingLeaked();
        }

        [Fact]
        public async Task A_redirect_isnt_followed_and_its_location_isnt_read()
        {
            stub.Respond("", HttpStatusCode.Found, location: $"https://api.stlouisfed.org/elsewhere?api_key={Key}");

            var result = await Client().GetObservationsAsync("DGS10", null, 1, default);

            Assert.Equal(FredOutcome.Failed, result.Outcome);
            Assert.Single(stub.Requests);
            NothingLeaked();
        }

        [Fact]
        public async Task A_failure_whose_message_carries_the_address_leaves_no_trace_of_the_key()
        {
            stub.Throw = uri => new HttpRequestException($"Connection refused ({uri})");
            var failed = await Client().GetObservationsAsync("DGS10", null, 1, default);
            stub.Throw = _ => new TaskCanceledException("timed out");
            var timedOut = await Client().GetObservationsAsync("UNRATE", null, 1, default);

            Assert.Equal((FredOutcome.Failed, FredOutcome.Failed), (failed.Outcome, timedOut.Outcome));
            Assert.DoesNotContain(Key, failed.ToString() + timedOut);
            NothingLeaked();
        }

        [Fact]
        public async Task A_429_is_told_apart()
        {
            stub.Respond("""{"error_code":429,"error_message":"Too Many Requests."}""", HttpStatusCode.TooManyRequests);
            Assert.Equal(FredOutcome.RateLimited, (await Client().GetObservationsAsync("DGS10", null, 1, default)).Outcome);
        }

        private sealed class StubHandler : HttpMessageHandler
        {
            private (string Body, HttpStatusCode Status, string? Location) next = ("{}", HttpStatusCode.OK, null);

            public List<string> Requests { get; } = [];
            public Func<Uri, Exception>? Throw { get; set; }

            public void Respond(string body, HttpStatusCode status = HttpStatusCode.OK, string? location = null) => next = (body, status, location);

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (Throw != null) throw Throw(request.RequestUri!);
                Requests.Add(request.RequestUri!.ToString());
                var response = new HttpResponseMessage(next.Status) { Content = new StringContent(next.Body, Encoding.UTF8, "application/json") };
                if (next.Location != null) response.Headers.Location = new Uri(next.Location);
                return Task.FromResult(response);
            }
        }
    }
}
