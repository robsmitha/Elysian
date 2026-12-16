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
    /// The public record's clients as the host builds them: Congress.gov (House votes and bills), senate.gov's XML
    /// and LDA.gov. Keys only in headers and only to their own hosts; logs with no key, address or name. The answers
    /// are made up in each source's shape (checked against the live sources on 2026-12-15).
    /// </summary>
    public sealed class CongressSourceClientTests : IDisposable
    {
        private const string CongressKey = "cg_0123456789abcdef0123456789abcdef";
        private const string LdaKey = "lda_0123456789abcdef0123456789abcdef";

        private readonly RoutingStub stub = new();
        private readonly LineLogger logs = new();
        private readonly ServiceProvider services;

        public CongressSourceClientTests()
        {
            var settings = new Dictionary<string, string?>
            {
                ["CongressApiSettings:ApiKey"] = CongressKey,
                ["LdaSettings:ApiKey"] = LdaKey,
            };
            var collection = new ServiceCollection();
            collection.AddLogging(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
            collection.AddInvestmentFeatures(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
            foreach (var name in new[] { CongressGovClient.HttpClientName, SenateVotesClient.HttpClientName, LdaClient.HttpClientName })
            {
                collection.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => stub);
            }
            services = collection.BuildServiceProvider();
        }

        public void Dispose() => services.Dispose();

        // ---- Congress.gov

        [Fact]
        public async Task House_votes_are_read_with_the_key_in_the_header_only()
        {
            stub.On("house-vote/119/2?", """
                {"houseRollCallVotes":[
                  {"congress":119,"sessionNumber":2,"rollCallNumber":412,"startDate":"2026-12-11T10:53:00-05:00","result":"Passed","legislationType":"HR","legislationNumber":"1234","sourceDataURL":"https://clerk.house.gov/evs/2026/roll412.xml"},
                  {"congress":119,"sessionNumber":2,"rollCallNumber":411,"startDate":"2026-12-10T23:30:00-05:00","result":"Agreed to","legislationType":"HRES","legislationNumber":"77"},
                  {"congress":119,"sessionNumber":2,"rollCallNumber":410,"startDate":"2026-12-10T12:00:00-05:00","result":"Passed","legislationType":"PN","legislationNumber":"5"}
                ],"pagination":{"count":3}}
                """);

            var result = await services.GetRequiredService<ICongressGov>().GetHouseVotesAsync(119, 2, default);

            Assert.Equal(CongressSourceOutcome.Ok, result.Outcome);
            Assert.Equal(3, result.Value!.Count);
            var vote = result.Value[0];
            Assert.Equal((412, new DateOnly(2026, 12, 11), "hr", (int?)1234), (vote.Number, vote.Date, vote.BillType, vote.BillNumber));
            // The day where it happened, not in UTC
            Assert.Equal(new DateOnly(2026, 12, 10), result.Value[1].Date);
            Assert.Equal(((string?)null, (int?)null), (result.Value[2].BillType, result.Value[2].BillNumber));

            var request = Assert.Single(stub.Requests);
            Assert.StartsWith("https://api.congress.gov/v3/house-vote/119/2?", request.Uri);
            Assert.DoesNotContain("api_key", request.Uri);
            Assert.DoesNotContain(CongressKey, request.Uri);
            Assert.Equal(CongressKey, request.ApiKey);
            NothingLeaked();
        }

        [Fact]
        public async Task How_each_member_voted_is_keyed_by_bioguide()
        {
            stub.On("/members", """
                {"houseRollCallVoteMemberVotes":{"voteQuestion":"On Passage","result":"Passed","results":[
                  {"bioguideID":"Z000001","voteCast":"Aye"},{"bioguideID":"Z000002","voteCast":"No"},{"bioguideID":"Z000003","voteCast":"Not Voting"}]}}
                """);

            var result = await services.GetRequiredService<ICongressGov>().GetHouseVoteMembersAsync(119, 2, 412, default);

            Assert.Equal("On Passage", result.Value!.Question);
            Assert.Equal(new Dictionary<string, string> { ["Z000001"] = "Yes", ["Z000002"] = "No", ["Z000003"] = "NotVoting" }, result.Value.Casts);
        }

        [Fact]
        public async Task A_bill_that_isnt_there_is_saved_as_not_found_not_as_a_failure()
        {
            stub.On("bill/119/hr/99999", "{}", HttpStatusCode.NotFound);
            stub.On("bill/119/hr/1234", """{"bill":{"title":"Example Widget Safety Act","introducedDate":"2026-02-03","sponsors":[{"bioguideId":"Z000009"}]}}""");

            var congressGov = services.GetRequiredService<ICongressGov>();
            var missing = await congressGov.GetBillAsync(119, "hr", 99999, default);
            var found = await congressGov.GetBillAsync(119, "hr", 1234, default);

            Assert.Equal((CongressSourceOutcome.Ok, false), (missing.Outcome, missing.Value!.Found));
            Assert.Equal(("Example Widget Safety Act", "Z000009", new DateOnly(2026, 2, 3)), (found.Value!.Title, found.Value.SponsorBioguide, found.Value.IntroducedOn!.Value));
        }

        [Fact]
        public async Task A_refused_key_is_refused_not_retried()
        {
            stub.On("house-vote", "{}", HttpStatusCode.Forbidden);
            var result = await services.GetRequiredService<ICongressGov>().GetHouseVotesAsync(119, 2, default);
            Assert.Equal(CongressSourceOutcome.Refused, result.Outcome);
            Assert.Single(stub.Requests);
        }

        // ---- senate.gov

        [Fact]
        public async Task The_senates_list_and_a_vote_are_read_from_its_xml()
        {
            stub.On("vote_menu_119_2.xml", """
                <?xml version="1.0" encoding="UTF-8"?>
                <vote_summary><votes>
                  <vote><vote_number>00308</vote_number><vote_date>15-Dec</vote_date><issue>H.R. 1234</issue>
                    <question>On Passage of the Bill
                    </question><result>Passed</result><title>Example Widget Safety Act</title>
                    <vote_tally><yeas>60</yeas><nays>38</nays></vote_tally></vote>
                </votes></vote_summary>
                """);
            stub.On("vote_119_2_00308.xml", """
                <?xml version="1.0" encoding="UTF-8"?>
                <roll_call_vote><vote_date>December 15, 2026,  04:41 PM</vote_date><vote_question_text>On Passage of the Bill (H.R. 1234)</vote_question_text>
                  <vote_result>Bill Passed</vote_result><document><document_type>H.R.</document_type><document_number>1234</document_number></document>
                  <count><yeas>60</yeas><nays>38</nays></count>
                  <members><member><lis_member_id>S901</lis_member_id><vote_cast>Yea</vote_cast></member>
                           <member><lis_member_id>S902</lis_member_id><vote_cast>Nay</vote_cast></member></members>
                </roll_call_vote>
                """);

            var senate = services.GetRequiredService<ISenateVotes>();
            var menu = await senate.GetMenuAsync(119, 2, default);
            var vote = await senate.GetVoteAsync(119, 2, 308, default);

            var summary = Assert.Single(menu.Value!);
            Assert.Equal((308, new DateOnly(2026, 12, 15), "On Passage of the Bill", 60, 38), (summary.Number, summary.Date, summary.Question, summary.Yes, summary.No));
            Assert.Equal(("hr", (int?)1234, new DateOnly(2026, 12, 15)), (vote.Value!.BillType, vote.Value.BillNumber, vote.Value.Date));
            Assert.Equal(new Dictionary<string, string> { ["S901"] = "Yes", ["S902"] = "No" }, vote.Value.Casts);
            Assert.All(stub.Requests, r => Assert.StartsWith("https://www.senate.gov/legislative/LIS/", r.Uri));
            Assert.All(stub.Requests, r => Assert.Null(r.ApiKey));
        }

        [Fact]
        public async Task Xml_with_a_dtd_is_refused()
        {
            stub.On("vote_menu_119_2.xml", """<?xml version="1.0"?><!DOCTYPE x [<!ENTITY e SYSTEM "file:///c:/windows/win.ini">]><vote_summary>&e;</vote_summary>""");
            var menu = await services.GetRequiredService<ISenateVotes>().GetMenuAsync(119, 2, default);
            Assert.Equal(CongressSourceOutcome.Failed, menu.Outcome);
        }

        // ---- LDA.gov

        [Fact]
        public async Task Lobbying_filings_follow_next_pages_on_lda_only()
        {
            stub.On("filings/?client_name=EXAMPLE%20WIDGETS", """
                {"next":"https://lda.gov/api/v1/filings/?page=2","results":[
                  {"filing_uuid":"00000000-0000-0000-0000-000000000001","filing_type":"Q3","filing_year":2026,"filing_period":"third_quarter",
                   "filing_document_url":"https://lda.gov/filings/public/filing/00000000-0000-0000-0000-000000000001/print/","income":"30000.00","expenses":null,
                   "dt_posted":"2026-10-20T12:00:00-04:00","client":{"id":101,"name":"EXAMPLE WIDGETS INC."},"registrant":{"name":"EXAMPLE FIRM LLP"},
                   "lobbying_activities":[{"description":"H.R. 1234, Example Widget Safety Act"},{"description":null}]}]}
                """);
            stub.On("filings/?page=2", """
                {"next":"https://elsewhere.example.com/api/v1/filings/?page=3","results":[
                  {"filing_uuid":"00000000-0000-0000-0000-000000000002","filing_type":"RR","filing_year":2026,"filing_period":"third_quarter",
                   "client":{"id":102,"name":"EXAMPLE WIDGETS, INC."},"lobbying_activities":[]}]}
                """);

            var filings = await services.GetRequiredService<ILobbyingSource>().GetFilingsAsync("EXAMPLE WIDGETS", 2026, "third_quarter", default);

            Assert.Equal(CongressSourceOutcome.Ok, filings.Outcome);
            Assert.Equal(2, filings.Value!.Count);
            var first = filings.Value[0];
            Assert.Equal((101, "EXAMPLE WIDGETS INC.", "EXAMPLE FIRM LLP", 30000m), (first.ClientId, first.ClientName, first.Registrant, first.Income!.Value));
            Assert.Equal(["H.R. 1234, Example Widget Safety Act"], first.Descriptions);
            // Page 3 is on another host: never asked for
            Assert.Equal(2, stub.Requests.Count);
            Assert.All(stub.Requests, r => Assert.StartsWith("https://lda.gov/api/v1/", r.Uri));
            Assert.All(stub.Requests, r => Assert.Equal("Token " + LdaKey, r.Authorization));
            NothingLeaked();
        }

        private void NothingLeaked() => Assert.All(logs.Lines, line =>
        {
            Assert.DoesNotContain(CongressKey, line);
            Assert.DoesNotContain(LdaKey, line);
            Assert.DoesNotContain("api.congress.gov", line, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("lda.gov/", line, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("EXAMPLE", line, StringComparison.OrdinalIgnoreCase);
        });

        private sealed class RoutingStub : HttpMessageHandler
        {
            private readonly List<(string Contains, string Body, HttpStatusCode Status)> routes = [];

            public List<(string Uri, string? ApiKey, string? Authorization)> Requests { get; } = [];

            public void On(string contains, string body, HttpStatusCode status = HttpStatusCode.OK) => routes.Insert(0, (contains, body, status));

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var uri = request.RequestUri!.AbsoluteUri;
                Requests.Add((uri, request.Headers.TryGetValues("X-Api-Key", out var keys) ? keys.Single() : null, request.Headers.Authorization?.ToString()));
                var route = routes.FirstOrDefault(r => uri.Contains(r.Contains, StringComparison.Ordinal));
                var response = route.Body == null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : new HttpResponseMessage(route.Status) { Content = new StringContent(route.Body, Encoding.UTF8, uri.EndsWith(".xml") ? "text/xml" : "application/json") };
                return Task.FromResult(response);
            }
        }
    }
}
