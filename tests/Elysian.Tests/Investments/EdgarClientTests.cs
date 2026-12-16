using System.Net;
using System.Text;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure;
using Elysian.Infrastructure.Services.Edgar;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elysian.Tests.Investments
{
    /// <summary>
    /// SEC EDGAR's client as the host builds it. The User-Agent carries a contact email, so these check it goes only
    /// to the SEC and never into a log; and that no company id is logged, since that would say what's held.
    /// </summary>
    public sealed class EdgarClientTests : IDisposable
    {
        private const string Contact = "Example Site contact@example.com";

        private readonly StubHandler stub = new();
        private readonly LineLogger logs = new();
        private readonly ServiceProvider services;

        public EdgarClientTests() => services = Build(Contact);

        public void Dispose() => services.Dispose();

        private ServiceProvider Build(string? userAgent, string? dataUrl = null)
        {
            var settings = new Dictionary<string, string?> { ["EdgarSettings:UserAgent"] = userAgent };
            if (dataUrl != null) settings["EdgarSettings:DataUrl"] = dataUrl;
            var collection = new ServiceCollection();
            collection.AddLogging(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
            collection.AddInvestmentFeatures(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
            collection.AddHttpClient(EdgarClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => stub);
            return collection.BuildServiceProvider();
        }

        private IEdgarClient Client(ServiceProvider? provider = null) => (provider ?? services).GetRequiredService<IEdgarClient>();

        private void NothingLeaked()
        {
            Assert.All(logs.Lines, line =>
            {
                Assert.DoesNotContain("contact@example.com", line);
                Assert.DoesNotContain("320193", line);
                Assert.DoesNotContain("sec.gov", line);
            });
        }

        // The shape of https://data.sec.gov/submissions/CIK0000320193.json, cut to a few rows
        private const string Submissions = """
            {"cik":"320193","name":"Apple Inc.","tickers":["AAPL"],"filings":{"recent":{
             "accessionNumber":["0000320193-26-000120","0000320193-26-000118","0001140361-26-044001","0000320193-26-000101","0000320193-26-000099"],
             "filingDate":["2026-12-11","2026-11-14","2026-11-10","2026-10-30","2026-10-01"],
             "acceptanceDateTime":["2026-12-11T16:30:12.000Z","2026-11-14T18:01:44.000Z","2026-11-10T09:12:00.000Z","2026-10-30T20:31:05.000Z","2026-10-01T12:00:00.000Z"],
             "form":["8-K","10-K","4","8-K","8-K/A"],
             "items":["5.02,9.01","","","2.02,9.01","Item 5.07"],
             "primaryDocument":["aapl-20261211.htm","aapl-20260926.htm","xslF345X05/wk-form4.xml","aapl-20261030.htm","aapl-20261001.htm"]}}}
            """;

        [Fact]
        public async Task Only_8Ks_are_kept_with_their_item_codes_and_the_SEC_gets_the_User_Agent()
        {
            stub.Respond(Submissions);

            var result = await Client().GetCurrentReportsAsync(320193, default);

            Assert.Equal(EdgarOutcome.Ok, result.Outcome);
            Assert.Equal([("8-K", new DateOnly(2026, 12, 11), "5.02,9.01"), ("8-K", new DateOnly(2026, 10, 30), "2.02,9.01"), ("8-K/A", new DateOnly(2026, 10, 1), "5.07")],
                result.Value!.Select(f => (f.Form, f.FiledOn, string.Join(',', f.Items))));
            Assert.Equal(("0000320193-26-000120", "aapl-20261211.htm"), (result.Value[0].Accession, result.Value[0].PrimaryDocument));
            Assert.Equal(new DateTimeOffset(2026, 12, 11, 16, 30, 12, TimeSpan.Zero), result.Value[0].AcceptedAt);
            var request = stub.Requests.Single();
            Assert.Equal("https://data.sec.gov/submissions/CIK0000320193.json", request.Url);
            Assert.Equal(Contact, request.UserAgent);
            NothingLeaked();
        }

        [Fact]
        public async Task The_ticker_list_reads_as_company_ids()
        {
            stub.Respond("""{"0":{"cik_str":320193,"ticker":"AAPL","title":"Apple Inc."},"1":{"cik_str":1067983,"ticker":"brk-b","title":"BERKSHIRE HATHAWAY INC"},"2":{"cik_str":0,"ticker":"X","title":"?"}}""");

            var result = await Client().GetTickersAsync(default);

            Assert.Equal([new EdgarCompany(320193, "AAPL"), new EdgarCompany(1067983, "BRK-B")], result.Value);
            Assert.Equal("https://www.sec.gov/files/company_tickers.json", stub.Requests.Single().Url);
        }

        [Fact]
        public async Task A_concept_keeps_only_10K_and_10Q_values_and_a_tag_that_isnt_one_is_never_sent()
        {
            // The shape of https://data.sec.gov/api/xbrl/companyconcept/CIK0000320193/us-gaap/Revenues.json, cut to a few rows
            stub.Respond("""
                {"cik":320193,"taxonomy":"us-gaap","tag":"Revenues","entityName":" Example Corp ","units":{"USD":[
                 {"start":"2025-01-01","end":"2025-12-31","val":460,"accn":"0001234567-26-000010","fy":2025,"fp":"FY","form":"10-K","filed":"2026-02-13"},
                 {"start":"2025-07-01","end":"2025-09-30","val":120,"accn":"0001234567-25-000040","fy":2025,"fp":"Q3","form":"10-Q","filed":"2025-10-31"},
                 {"start":"2025-01-01","end":"2025-12-31","val":460,"accn":"0001234567-26-000099","form":"8-K","filed":"2026-02-01"},
                 {"end":"2025-12-31","val":null,"accn":"0001234567-26-000010","form":"10-K","filed":"2026-02-13"},
                 {"start":"2025-01-01","end":"2025-12-31","val":461,"accn":"0001234567-26-000011","form":"10-K/A","filed":"2026-03-01"}]}}
                """);

            var result = await Client().GetConceptAsync(320193, "us-gaap", "Revenues", default);

            Assert.Equal(EdgarOutcome.Ok, result.Outcome);
            Assert.Equal("Example Corp", result.Value!.EntityName);
            Assert.Equal([("10-K", 460m), ("10-Q", 120m), ("10-K/A", 461m)], result.Value.Facts.Select(f => (f.Form, f.Value)));
            Assert.Equal(new ConceptFact("USD", new DateOnly(2025, 7, 1), new DateOnly(2025, 9, 30), 120m, "0001234567-25-000040", "10-Q", new DateOnly(2025, 10, 31)),
                result.Value.Facts[1]);
            Assert.Equal("https://data.sec.gov/api/xbrl/companyconcept/CIK0000320193/us-gaap/Revenues.json", stub.Requests.Single().Url);
            NothingLeaked();

            Assert.Equal(EdgarOutcome.NotFound, (await Client().GetConceptAsync(320193, "us-gaap", "../submissions/x", default)).Outcome);
            Assert.Single(stub.Requests);
        }

        [Fact]
        public void Company_figures_resolve_as_the_host_builds_them_sharing_the_scopes_filings_service()
        {
            using var platform = MarketTestKit.Platform();
            var collection = new ServiceCollection();
            collection.AddLogging();
            collection.AddSingleton(platform);
            collection.AddSingleton(TimeProvider.System);
            collection.AddInvestmentFeatures(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["EdgarSettings:UserAgent"] = Contact }).Build());
            using var provider = collection.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
            using var scope = provider.CreateScope();

            Assert.IsType<CompanyFiguresService>(scope.ServiceProvider.GetRequiredService<ICompanyFigures>());
            Assert.Same(scope.ServiceProvider.GetRequiredService<EdgarFilingsService>(), scope.ServiceProvider.GetRequiredService<IFilingData>());
            // Filing text (Phase 5): without a storage account nothing is kept
            Assert.IsType<FilingTextService>(scope.ServiceProvider.GetRequiredService<IFilingText>());
            Assert.IsType<NoFilingTextStore>(scope.ServiceProvider.GetRequiredService<IFilingTextStore>());

            // With the host's storage account, it's kept there
            collection.AddSingleton(new Azure.Storage.Blobs.BlobServiceClient("UseDevelopmentStorage=true"));
            using var withStorage = collection.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
            Assert.IsType<BlobFilingTextStore>(withStorage.GetRequiredService<IFilingTextStore>());
        }

        [Fact]
        public async Task The_filings_list_keeps_the_forms_asked_for_with_their_period_and_the_companys_name()
        {
            stub.Respond("""
                {"cik":"320193","name":" Apple Inc. ","filings":{"recent":{
                 "accessionNumber":["0000320193-26-000120","0000320193-26-000118","0001140361-26-044001","0000320193-26-000101"],
                 "filingDate":["2026-12-11","2026-11-14","2026-11-10","2026-10-30"],
                 "acceptanceDateTime":["2026-12-11T16:30:12.000Z","2026-11-14T18:01:44.000Z","2026-11-10T09:12:00.000Z","2026-10-30T20:31:05.000Z"],
                 "reportDate":["2026-12-11","2026-09-26","","2026-10-30"],
                 "form":["8-K","10-K","4","10-Q"],
                 "items":["5.02,9.01","","",""],
                 "primaryDocument":["aapl-20261211.htm","aapl-20260926.htm","xslF345X05/wk-form4.xml","aapl-20261030.htm"]}}}
                """);

            var result = await Client().GetFilingsAsync(320193, new HashSet<string> { "10-K", "8-K" }, default);

            Assert.Equal("Apple Inc.", result.Value!.Company);
            Assert.Equal([("8-K", new DateOnly(2026, 12, 11)), ("10-K", new DateOnly(2026, 9, 26))], result.Value.Filings.Select(f => (f.Form, f.ReportDate!.Value)));
            NothingLeaked();
        }

        [Fact]
        public async Task A_filings_folder_and_its_documents_come_only_from_the_SECs_archive_by_names_EDGAR_uses()
        {
            stub.Respond("""{"directory":{"item":[{"name":"aapl-20261030.htm","type":"text.gif"},{"name":"aapl-ex991.htm"},{"name":"../secret"},{"name":""}],"name":"/Archives/edgar/data/320193/000032019326000101"}}""");
            var index = await Client().GetFilingIndexAsync(320193, "0000320193-26-000101", default);
            Assert.Equal(["aapl-20261030.htm", "aapl-ex991.htm"], index.Value);
            Assert.Equal("https://www.sec.gov/Archives/edgar/data/320193/000032019326000101/index.json", stub.Requests[^1].Url);

            stub.Respond("<html><body><p>Results for the quarter.</p></body></html>");
            var document = await Client().GetDocumentAsync(320193, "0000320193-26-000101", "aapl-ex991.htm", default);
            Assert.Equal(EdgarOutcome.Ok, document.Outcome);
            Assert.Contains("Results for the quarter.", document.Value!.Html);
            Assert.False(document.Value.Cut);
            Assert.Equal(("https://www.sec.gov/Archives/edgar/data/320193/000032019326000101/aapl-ex991.htm", Contact), stub.Requests[^1]);

            // Not a name or an accession number EDGAR uses: never sent
            var sent = stub.Requests.Count;
            Assert.Equal(EdgarOutcome.NotFound, (await Client().GetDocumentAsync(320193, "0000320193-26-000101", "../index.json", default)).Outcome);
            Assert.Equal(EdgarOutcome.NotFound, (await Client().GetDocumentAsync(320193, "../../x", "a.htm", default)).Outcome);
            Assert.Equal(EdgarOutcome.NotFound, (await Client().GetFilingIndexAsync(320193, "12345", default)).Outcome);
            Assert.Equal(sent, stub.Requests.Count);

            stub.Respond("Too many", HttpStatusCode.TooManyRequests);
            Assert.Equal(EdgarOutcome.RateLimited, (await Client().GetDocumentAsync(320193, "0000320193-26-000101", "aapl-ex991.htm", default)).Outcome);
            NothingLeaked();
        }

        [Fact]
        public async Task Without_a_contact_nothing_is_sent()
        {
            using var none = Build(null);

            Assert.Equal(EdgarOutcome.Refused, (await Client(none).GetCurrentReportsAsync(320193, default)).Outcome);
            Assert.Empty(stub.Requests);
        }

        [Fact]
        public async Task The_contact_never_goes_anywhere_but_the_SEC()
        {
            using var elsewhere = Build(Contact, "https://example.com/");
            using var plain = Build(Contact, "http://data.sec.gov/");

            Assert.Equal(EdgarOutcome.Refused, (await Client(elsewhere).GetCurrentReportsAsync(320193, default)).Outcome);
            Assert.Equal(EdgarOutcome.Refused, (await Client(plain).GetCurrentReportsAsync(320193, default)).Outcome);
            Assert.Empty(stub.Requests);
            NothingLeaked();
        }

        [Theory]
        [InlineData(HttpStatusCode.Forbidden, EdgarOutcome.Refused)]
        [InlineData(HttpStatusCode.TooManyRequests, EdgarOutcome.RateLimited)]
        [InlineData(HttpStatusCode.NotFound, EdgarOutcome.NotFound)]
        [InlineData(HttpStatusCode.ServiceUnavailable, EdgarOutcome.Failed)]
        [InlineData(HttpStatusCode.MovedPermanently, EdgarOutcome.Failed)]
        public async Task Each_answer_is_told_apart(HttpStatusCode status, EdgarOutcome outcome)
        {
            stub.Respond("<html>Your Request Originates from an Undeclared Automated Tool</html>", status, location: "https://example.com/elsewhere");

            Assert.Equal(outcome, (await Client().GetCurrentReportsAsync(320193, default)).Outcome);
            Assert.Single(stub.Requests);
            NothingLeaked();
        }

        [Fact]
        public async Task A_failure_leaves_no_trace_of_the_company_or_the_contact()
        {
            stub.Throw = uri => new HttpRequestException($"Connection refused ({uri})");

            var result = await Client().GetCurrentReportsAsync(320193, default);

            Assert.Equal(EdgarOutcome.Failed, result.Outcome);
            NothingLeaked();
        }

        [Theory]
        [InlineData("Example Site contact@example.com", true)]
        [InlineData("robsmitha.com someone@example.co", true)]
        [InlineData("contact@example.com", false)]
        [InlineData("Example Site", false)]
        [InlineData("@Microsoft.KeyVault(VaultName=kv;SecretName=edgar-user-agent)", false)]
        [InlineData("Example Site contact@example", false)]
        [InlineData("Example\r\nX-Evil: 1 a@b.com", false)]
        [InlineData("", false)]
        public void Only_a_name_and_an_email_is_sent_as_the_contact(string userAgent, bool sent) =>
            Assert.Equal(sent, EdgarUserAgentHandler.IsContact(userAgent));

        [Fact]
        public async Task An_unresolved_Key_Vault_reference_is_never_sent()
        {
            using var unresolved = Build("@Microsoft.KeyVault(VaultName=kv;SecretName=edgar-user-agent)");

            Assert.Equal(EdgarOutcome.Refused, (await Client(unresolved).GetCurrentReportsAsync(320193, default)).Outcome);
            Assert.Empty(stub.Requests);
        }

        [Theory]
        [InlineData("5.02", "5.02")]
        [InlineData("Item 2.02", "2.02")]
        [InlineData("2.02 ", null)]
        [InlineData("<b>", null)]
        [InlineData("9.01.1", null)]
        public void Item_codes_are_read_strictly(string raw, string? code) => Assert.Equal(code, EdgarClient.ItemCode(raw));

        private sealed class StubHandler : HttpMessageHandler
        {
            private (string Body, HttpStatusCode Status, string? Location) next = ("{}", HttpStatusCode.OK, null);

            public List<(string Url, string UserAgent)> Requests { get; } = [];
            public Func<Uri, Exception>? Throw { get; set; }

            public void Respond(string body, HttpStatusCode status = HttpStatusCode.OK, string? location = null) => next = (body, status, location);

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (Throw != null) throw Throw(request.RequestUri!);
                Requests.Add((request.RequestUri!.ToString(), string.Join(" ", request.Headers.GetValues("User-Agent"))));
                var response = new HttpResponseMessage(next.Status) { Content = new StringContent(next.Body, Encoding.UTF8, "application/json") };
                if (next.Location != null) response.Headers.Location = new Uri(next.Location);
                return Task.FromResult(response);
            }
        }
    }
}
