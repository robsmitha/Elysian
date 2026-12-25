using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Platform;
using Elysian.Application.Features.Stays;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Elysian.Tests.Stays
{
    /// <summary>
    /// A property kept in step with the other sites it is listed on: their calendars read and their
    /// reservations closing nights here, and this property's taken nights published for them. It is 10 in the
    /// morning on Thursday 24 December 2026 in New York. Nothing here touches the network: the calendars are
    /// handed over by a stand-in, and the real fetcher is tried only with answers made up on the spot.
    /// </summary>
    public class StayFeedTests : IDisposable
    {
        private const string Airbnb = "https://www.airbnb.com/calendar/ical/12345.ics?s=0123456789abcdef";
        private const string Vrbo = "https://www.vrbo.com/icalendar/abcdef0123456789.ics";

        private readonly Clock clock = new(new DateTimeOffset(2026, 12, 24, 15, 0, 0, TimeSpan.Zero));
        private readonly TestHost host;
        private readonly FakeFetcher fetcher = new();
        private readonly List<OutgoingEmail> sent = [];
        private readonly Mock<IEmailService> email = new();
        private readonly Guid propertyId = Guid.NewGuid();

        public StayFeedTests()
        {
            host = new TestHost(clock: clock);
            email.Setup(e => e.SendAsync(It.IsAny<OutgoingEmail>(), It.IsAny<CancellationToken>()))
                .Callback<OutgoingEmail, CancellationToken>((message, _) => sent.Add(message))
                .ReturnsAsync((string?)null);
            host.Context.StayProperties.Add(new StayProperty
            {
                StayPropertyId = propertyId, Slug = "lake-cabin", Name = "The Lake Cabin", MaxGuests = 6, Bedrooms = 3, Beds = 4, Bathrooms = 2.5m, TimeZone = "America/New_York",
                CheckInTime = new TimeOnly(15, 0), CheckOutTime = new TimeOnly(11, 0), Status = StayPropertyStatuses.Listed, NightlyRateCents = 20000,
            });
            host.Context.TenantDomains.Add(new TenantDomain { Host = "lake.example.com", Kind = TenantDomainKinds.Custom, Status = TenantDomainStatuses.Active, IsPrimary = true });
            host.Context.SaveChanges();
        }

        public void Dispose() => host.Dispose();

        private static DateOnly Jan(int day) => new(2027, 1, day);

        private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

        // ---- Reading a calendar file

        [Fact]
        public void A_calendar_as_Airbnb_writes_one_is_read_as_its_reservations_with_nothing_else_from_it_kept()
        {
            // Written in the shape Airbnb publishes: all-day entries, end before start in each, a long line folded
            const string file = """
                BEGIN:VCALENDAR
                PRODID;X-RICAL-TZSOURCE=TZINFO:-//Airbnb Inc//Hosting Calendar 0.8.8//EN
                CALSCALE:GREGORIAN
                VERSION:2.0
                BEGIN:VEVENT
                DTEND;VALUE=DATE:20270108
                DTSTART;VALUE=DATE:20270104
                UID:1418fb94e984-5c1ad1e3a7f6b4bd9b9e2ad@airbnb.com
                DESCRIPTION:Reservation URL: https://www.airbnb.com/hosting/reservations/de
                 tails/HMABCDEFGH\nPhone Number (Last 4 Digits): 1234
                SUMMARY:Reserved
                END:VEVENT
                BEGIN:VEVENT
                DTEND;VALUE=DATE:20270120
                DTSTART;VALUE=DATE:20270115
                UID:7f662ec65913-e4b8b0c9a1d2@airbnb.com
                SUMMARY:Airbnb (Not available)
                END:VEVENT
                END:VCALENDAR
                """;

            var read = StayCalendarReader.Read(file.Replace("\r\n", "\n").Replace("\n", "\r\n"), NewYork);

            Assert.True(read.IsCalendar);
            Assert.Equal(0, read.Skipped);
            Assert.Equal([
                new StayFeedEvent("1418fb94e984-5c1ad1e3a7f6b4bd9b9e2ad@airbnb.com", Jan(4), Jan(8), "Reserved"),
                new StayFeedEvent("7f662ec65913-e4b8b0c9a1d2@airbnb.com", Jan(15), Jan(20), "Airbnb (Not available)"),
            ], read.Events);
        }

        [Fact]
        public void A_calendar_as_Vrbo_writes_one_with_bare_line_ends_and_a_guests_name_in_the_title_is_read_the_same_way()
        {
            const string file = "BEGIN:VCALENDAR\nVERSION:2.0\nPRODID:-//HomeAway.com, Inc.//EN\nBEGIN:VEVENT\nUID:a1b2c3d4e5f6@vrbo.com\nDTSTAMP:20261224T150000Z\n"
                + "DTSTART;VALUE=DATE:20270201\nDTEND;VALUE=DATE:20270205\nSUMMARY:Reserved - Jordan\\, party of 4\nEND:VEVENT\nEND:VCALENDAR\n";

            var read = StayCalendarReader.Read(file, NewYork);

            Assert.Equal([new StayFeedEvent("a1b2c3d4e5f6@vrbo.com", new DateOnly(2027, 2, 1), new DateOnly(2027, 2, 5), "Reserved - Jordan, party of 4")], read.Events);
        }

        [Fact]
        public void Entries_given_as_moments_durations_or_a_single_day_are_read_as_nights_where_the_property_is()
        {
            var read = StayCalendarReader.Read(Cal(
                // Three in the morning UTC on the 5th is still the evening of the 4th in New York
                "BEGIN:VEVENT\r\nUID:utc\r\nDTSTART:20270105T030000Z\r\nDTEND:20270108T160000Z\r\nEND:VEVENT\r\n",
                // A time with a zone named is taken as the date written
                "BEGIN:VEVENT\r\nUID:zoned\r\nDTSTART;TZID=America/New_York:20270110T150000\r\nDTEND;TZID=America/New_York:20270112T110000\r\nEND:VEVENT\r\n",
                "BEGIN:VEVENT\r\nUID:lasting\r\nDTSTART;VALUE=DATE:20270115\r\nDURATION:P1W2D\r\nEND:VEVENT\r\n",
                "BEGIN:VEVENT\r\nUID:one-day\r\nDTSTART;VALUE=DATE:20270128\r\nEND:VEVENT\r\n",
                // Ends the day it starts: still that night
                "BEGIN:VEVENT\r\nUID:same-day\r\nDTSTART;VALUE=DATE:20270130\r\nDTEND;VALUE=DATE:20270130\r\nEND:VEVENT\r\n",
                // A quoted parameter with a colon in it doesn't end the name early
                "BEGIN:VEVENT\r\nUID:quoted\r\nDTSTART;X-NOTE=\"a:b\";VALUE=DATE:20270202\r\nDTEND;VALUE=DATE:20270203\r\nEND:VEVENT\r\n"), NewYork);

            Assert.Equal([("utc", Jan(4), Jan(8)), ("zoned", Jan(10), Jan(12)), ("lasting", Jan(15), Jan(24)), ("one-day", Jan(28), Jan(29)), ("same-day", Jan(30), Jan(31)),
                ("quoted", new DateOnly(2027, 2, 2), new DateOnly(2027, 2, 3))], read.Events.Select(e => (e.Uid, e.Start, e.End)));
        }

        [Fact]
        public void What_the_reader_doesnt_understand_is_left_out_and_counted_never_guessed_at()
        {
            var read = StayCalendarReader.Read(Cal(
                Ev("kept", "20270104", "20270108"),
                "BEGIN:VEVENT\r\nUID:cancelled\r\nSTATUS:CANCELLED\r\nDTSTART;VALUE=DATE:20270110\r\nDTEND;VALUE=DATE:20270112\r\nEND:VEVENT\r\n",
                "BEGIN:VEVENT\r\nUID:repeating\r\nRRULE:FREQ=WEEKLY\r\nDTSTART;VALUE=DATE:20270110\r\nDTEND;VALUE=DATE:20270112\r\nEND:VEVENT\r\n",
                "BEGIN:VEVENT\r\nUID:no-date\r\nSUMMARY:Reserved\r\nEND:VEVENT\r\n",
                "BEGIN:VEVENT\r\nUID:not-a-date\r\nDTSTART;VALUE=DATE:soon\r\nEND:VEVENT\r\n",
                "BEGIN:VEVENT\r\nUID:three-years\r\nDTSTART;VALUE=DATE:20270101\r\nDTEND;VALUE=DATE:20300101\r\nEND:VEVENT\r\n",
                // The same id twice: the first is the one kept
                Ev("kept", "20270120", "20270122")), NewYork);

            Assert.Equal((true, 6), (read.IsCalendar, read.Skipped));
            Assert.Equal(new StayFeedEvent("kept", Jan(4), Jan(8), "Reserved"), Assert.Single(read.Events));
        }

        [Fact]
        public void An_entry_with_no_id_gets_one_from_its_dates_and_a_title_is_cleaned_of_anything_that_isnt_words()
        {
            var read = StayCalendarReader.Read(Cal(
                "BEGIN:VEVENT\r\nDTSTART;VALUE=DATE:20270104\r\nDTEND;VALUE=DATE:20270108\r\nSUMMARY:  Closed\\nfor   repairs\\; back soon \r\nEND:VEVENT\r\n",
                "BEGIN:VEVENT\r\nUID:" + new string('x', 400) + "\r\nDTSTART;VALUE=DATE:20270110\r\nDTEND;VALUE=DATE:20270112\r\nEND:VEVENT\r\n"), NewYork);

            Assert.Equal(("20270104-20270108", "Closed for repairs; back soon"), (read.Events[0].Uid, read.Events[0].Summary));
            Assert.StartsWith("sha256:", read.Events[1].Uid);
            Assert.True(read.Events[1].Uid.Length <= StayBlock.MaxUidLength);
            // The same every time, so the reservation is found again on the next read
            Assert.Equal(read.Events[1].Uid, StayCalendarReader.Read(Cal(
                "BEGIN:VEVENT\r\nUID:" + new string('x', 400) + "\r\nDTSTART;VALUE=DATE:20270110\r\nDTEND;VALUE=DATE:20270112\r\nEND:VEVENT\r\n"), NewYork).Events[0].Uid);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("<!DOCTYPE html><html><body>Sign in to continue</body></html>")]
        [InlineData("BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VEVENT\r\nUID:cut-off\r\nDTSTART;VALUE=DATE:20270104")]
        [InlineData("{\"error\":\"not found\"}")]
        public void Text_that_isnt_a_whole_calendar_says_nothing_about_what_is_reserved(string? text)
        {
            var read = StayCalendarReader.Read(text, NewYork);

            Assert.False(read.IsCalendar);
            Assert.Empty(read.Events);
        }

        [Fact]
        public void A_calendar_with_no_reservations_is_a_calendar_and_one_with_thousands_is_read_up_to_a_limit()
        {
            Assert.Equal((true, 0), (StayCalendarReader.Read(Cal(), NewYork).IsCalendar, StayCalendarReader.Read(Cal(), NewYork).Events.Count));

            var many = StayCalendarReader.Read(Cal([.. Enumerable.Range(0, StayCalendarReader.MaxEvents + 25).Select(i => Ev("e" + i, "20270104", "20270108"))]), NewYork);
            Assert.Equal((StayCalendarReader.MaxEvents, 25), (many.Events.Count, many.Skipped));
        }

        // ---- Writing one

        [Fact]
        public void What_is_written_is_a_calendar_any_reader_takes_with_short_lines_and_our_own_reader_reads_it_back()
        {
            var file = StayCalendarWriter.Write("The Lake Cabin; north, by the water " + new string((char)0xE9, 60), "stays.calendar",
                [("a1", Jan(4), Jan(8), "Reserved"), ("b2", Jan(10), Jan(12), "Not available")], clock.Now);

            Assert.StartsWith("BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Elysian//Stays//EN\r\n", file);
            Assert.EndsWith("END:VCALENDAR\r\n", file);
            Assert.DoesNotContain("\n", file.Replace("\r\n", ""));
            Assert.All(file.Split("\r\n"), line => Assert.True(Encoding.UTF8.GetByteCount(line) <= 75, line));
            Assert.Contains("X-WR-CALNAME:The Lake Cabin\\; north\\, by the water", file);
            Assert.Contains("UID:a1@stays.calendar\r\nDTSTAMP:20261224T150000Z\r\nDTSTART;VALUE=DATE:20270104\r\nDTEND;VALUE=DATE:20270108\r\nSUMMARY:Reserved\r\n", file);

            var back = StayCalendarReader.Read(file, NewYork);
            Assert.Equal([("a1@stays.calendar", Jan(4), Jan(8), "Reserved"), ("b2@stays.calendar", Jan(10), Jan(12), "Not available")],
                back.Events.Select(e => (e.Uid, e.Start, e.End, e.Summary!)));
        }

        // ---- Which addresses may be fetched

        [Theory]
        [InlineData("https://www.airbnb.com/calendar/ical/12345.ics?s=abc")]
        [InlineData("https://www.vrbo.com/icalendar/abc.ics")]
        [InlineData("  https://calendar.example.org/feed  ")]
        [InlineData("https://8.8.8.8/feed.ics")]
        [InlineData("https://[2606:4700:4700::1111]/feed.ics")]
        public void A_public_https_address_may_be_read(string url) => Assert.Null(StayFeedAddresses.Problem(url));

        [Theory]
        [InlineData(null, StayFeedAddresses.NotAnAddress)]
        [InlineData("", StayFeedAddresses.NotAnAddress)]
        [InlineData("airbnb", StayFeedAddresses.NotAnAddress)]
        [InlineData("www.airbnb.com/calendar/ical/1.ics", StayFeedAddresses.NotAnAddress)]
        [InlineData("ftp://example.org/feed.ics", StayFeedAddresses.NotAnAddress)]
        [InlineData("file:///c:/windows/win.ini", StayFeedAddresses.NotAnAddress)]
        [InlineData("http://www.airbnb.com/calendar/ical/1.ics", StayFeedAddresses.NotHttps)]
        [InlineData("http://localhost/feed.ics", StayFeedAddresses.NotHttps)]
        [InlineData("http://127.0.0.1/feed.ics", StayFeedAddresses.NotHttps)]
        [InlineData("webcal://www.airbnb.com/calendar/ical/1.ics", StayFeedAddresses.NotHttps)]
        [InlineData("https://localhost/feed.ics", StayFeedAddresses.NotPublic)]
        [InlineData("https://LOCALHOST./feed.ics", StayFeedAddresses.NotPublic)]
        [InlineData("https://intranet/feed.ics", StayFeedAddresses.NotPublic)]
        [InlineData("https://db.internal/feed.ics", StayFeedAddresses.NotPublic)]
        [InlineData("https://printer.local/feed.ics", StayFeedAddresses.NotPublic)]
        [InlineData("https://app.localhost/feed.ics", StayFeedAddresses.NotPublic)]
        [InlineData("https://127.0.0.1/feed.ics", StayFeedAddresses.NotPublic)]
        [InlineData("https://10.0.0.5/feed.ics", StayFeedAddresses.NotPublic)]
        [InlineData("https://172.16.0.1/feed.ics", StayFeedAddresses.NotPublic)]
        [InlineData("https://192.168.1.1/feed.ics", StayFeedAddresses.NotPublic)]
        [InlineData("https://169.254.169.254/latest/meta-data/", StayFeedAddresses.NotPublic)]
        [InlineData("https://[::1]/feed.ics", StayFeedAddresses.NotPublic)]
        [InlineData("https://[fd00::1]/feed.ics", StayFeedAddresses.NotPublic)]
        [InlineData("https://[::ffff:10.0.0.1]/feed.ics", StayFeedAddresses.NotPublic)]
        [InlineData("https://www.airbnb.com:8443/feed.ics", StayFeedAddresses.NotPublic)]
        [InlineData("https://www.airbnb.com:80/feed.ics", StayFeedAddresses.NotPublic)]
        [InlineData("https://user:secret@www.airbnb.com/feed.ics", StayFeedAddresses.NotPublic)]
        public void Anything_else_is_refused_with_the_reason(string? url, string problem) => Assert.Equal(problem, StayFeedAddresses.Problem(url));

        [Fact]
        public void An_address_too_long_to_keep_is_refused_and_webcal_is_kept_as_the_https_it_stands_for()
        {
            Assert.Equal(StayFeedAddresses.TooLong, StayFeedAddresses.Problem("https://www.airbnb.com/" + new string('a', StayFeed.MaxUrlLength)));
            Assert.Equal("https://www.airbnb.com/calendar/ical/1.ics", StayFeedAddresses.Clean("  webcal://www.airbnb.com/calendar/ical/1.ics "));
            Assert.Equal("www.airbnb.com", StayFeedAddresses.HostOf(Airbnb));
        }

        [Theory]
        [InlineData("8.8.8.8", true)]
        [InlineData("151.101.1.140", true)]
        [InlineData("2606:4700:4700::1111", true)]
        [InlineData("0.0.0.0", false)]
        [InlineData("127.0.0.1", false)]
        [InlineData("127.255.255.254", false)]
        [InlineData("10.255.255.255", false)]
        [InlineData("100.64.0.1", false)]
        [InlineData("100.127.255.255", false)]
        [InlineData("100.128.0.1", true)]
        [InlineData("169.254.169.254", false)]
        [InlineData("172.15.255.255", true)]
        [InlineData("172.16.0.1", false)]
        [InlineData("172.31.255.255", false)]
        [InlineData("172.32.0.1", true)]
        [InlineData("192.168.0.1", false)]
        [InlineData("192.0.2.1", false)]
        [InlineData("198.18.0.1", false)]
        [InlineData("198.51.100.7", false)]
        [InlineData("203.0.113.7", false)]
        [InlineData("224.0.0.1", false)]
        [InlineData("255.255.255.255", false)]
        [InlineData("::", false)]
        [InlineData("::1", false)]
        [InlineData("fe80::1", false)]
        [InlineData("fc00::1", false)]
        [InlineData("fd12:3456::1", false)]
        [InlineData("ff02::1", false)]
        [InlineData("::ffff:192.168.1.1", false)]
        [InlineData("::ffff:8.8.8.8", true)]
        [InlineData("64:ff9b::7f00:1", false)]
        [InlineData("64:ff9b::808:808", true)]
        [InlineData("2002:0a00:0001::1", false)]
        [InlineData("2001:db8::1", false)]
        public void Only_addresses_on_the_public_internet_are_ever_connected_to(string address, bool isPublic) =>
            Assert.Equal(isPublic, StayFeedAddresses.IsPublic(IPAddress.Parse(address)));

        [Fact]
        public void A_name_that_points_anywhere_private_is_refused_whole_even_if_it_points_somewhere_public_too()
        {
            Assert.Equal([IPAddress.Parse("8.8.8.8")], StayFeedFetcher.PublicOnly([IPAddress.Parse("8.8.8.8")]));
            Assert.Equal(StayFeedAddresses.NotPublic, Assert.Throws<HttpRequestException>(() => StayFeedFetcher.PublicOnly([IPAddress.Parse("8.8.8.8"), IPAddress.Parse("10.0.0.1")])).Message);
            Assert.Throws<HttpRequestException>(() => StayFeedFetcher.PublicOnly([]));

            using var handler = StayFeedFetcher.NewHandler();
            Assert.False(handler.AllowAutoRedirect);
            Assert.False(handler.UseCookies);
            Assert.False(handler.UseProxy);
            Assert.NotNull(handler.ConnectCallback);
        }

        // ---- The fetcher, with answers made up on the spot

        [Fact]
        public async Task The_fetcher_returns_a_calendars_text_and_never_sends_anything_to_an_address_that_fails_the_checks()
        {
            // A byte-order mark in front, as some servers send
            var answers = new Answers(_ => Text((char)0xFEFF + Cal(Ev("a", "20270104", "20270108"))));
            var fetch = await Fetcher(answers).FetchAsync(Airbnb);
            Assert.StartsWith("BEGIN:VCALENDAR", fetch.Text);
            Assert.Null(fetch.Error);
            var request = Assert.Single(answers.Requests);
            Assert.Equal((Airbnb, false, false), (request.RequestUri!.ToString(), request.Headers.Contains("Cookie"), request.Headers.Contains("Authorization")));

            foreach (var bad in new[] { "http://www.airbnb.com/x.ics", "https://127.0.0.1/x.ics", "https://localhost/x.ics", "https://169.254.169.254/latest/meta-data/" })
            {
                var refused = new Answers(_ => Text(Cal()));
                Assert.NotNull((await Fetcher(refused).FetchAsync(bad)).Error);
                Assert.Empty(refused.Requests);
            }
        }

        [Fact]
        public async Task A_redirect_is_followed_only_to_an_address_that_passes_the_same_checks_and_only_a_few_times()
        {
            // To another public https address: followed
            var hops = new Answers(r => r.RequestUri!.Host == "www.airbnb.com" ? Redirect("https://calendar.airbnb.com/ical/1.ics") : Text(Cal()));
            Assert.NotNull((await Fetcher(hops).FetchAsync(Airbnb)).Text);
            Assert.Equal(["www.airbnb.com", "calendar.airbnb.com"], hops.Requests.Select(r => r.RequestUri!.Host));

            // To the cloud's metadata service, to this machine, to plain http: refused before anything is sent there
            foreach (var (to, problem) in new[] { ("https://169.254.169.254/latest/meta-data/", StayFeedAddresses.NotPublic), ("https://localhost/admin", StayFeedAddresses.NotPublic),
                         ("http://www.airbnb.com/ical/1.ics", StayFeedAddresses.NotHttps), ("//10.0.0.1/x", StayFeedAddresses.NotPublic) })
            {
                var inward = new Answers(_ => Redirect(to));
                var fetch = await Fetcher(inward).FetchAsync(Airbnb);
                Assert.Equal((null, problem), (fetch.Text, fetch.Error));
                Assert.All(inward.Requests, r => Assert.Equal("www.airbnb.com", r.RequestUri!.Host));
            }

            // Round and round
            var loop = new Answers(r => Redirect("https://www.airbnb.com/again?n=" + Guid.NewGuid().ToString("N")));
            Assert.Equal(StayFeedFetcher.TooManyRedirects, (await Fetcher(loop).FetchAsync(Airbnb)).Error);
            Assert.Equal(StayFeedFetcher.MaxRedirects + 1, loop.Requests.Count);
        }

        [Fact]
        public async Task What_goes_wrong_at_the_other_end_comes_back_as_words_of_ours_and_never_as_an_exception_or_the_servers_own_text()
        {
            Assert.Equal(StayFeedFetcher.Refused(HttpStatusCode.NotFound),
                (await Fetcher(new Answers(_ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("secret detail from the server") })).FetchAsync(Airbnb)).Error);
            Assert.Equal(StayFeedFetcher.TooLarge, (await Fetcher(new Answers(_ => Text(new string('x', StayFeedFetcher.MaxBytes + 1)))).FetchAsync(Airbnb)).Error);
            Assert.Equal(StayFeedFetcher.Slow, (await Fetcher(new Answers(_ => throw new TaskCanceledException("timed out"))).FetchAsync(Airbnb)).Error);
            Assert.Equal(StayFeedFetcher.Unreachable, (await Fetcher(new Answers(_ => throw new HttpRequestException("No such host is known. (secret.internal:443)"))).FetchAsync(Airbnb)).Error);
            // What the connecting handler says when the name points somewhere private
            Assert.Equal(StayFeedAddresses.NotPublic, (await Fetcher(new Answers(_ => throw new HttpRequestException(StayFeedAddresses.NotPublic))).FetchAsync(Airbnb)).Error);
        }

        // ---- A property following another site's calendar

        [Fact]
        public async Task Adding_a_calendar_reads_it_there_and_then_and_its_reservations_close_the_same_nights_here()
        {
            fetcher.Answers[Airbnb] = Cal(Ev("r1", "20270104", "20270108"), Ev("r2", "20270115", "20270117", "Airbnb (Not available)"));

            var calendars = await Add("  Airbnb  ", "  webcal://www.airbnb.com/calendar/ical/12345.ics?s=0123456789abcdef ");

            var feed = Assert.Single(calendars.Feeds);
            // The address comes back as its host alone: the rest is the other site's secret
            Assert.Equal(("Airbnb", "www.airbnb.com", 2, 0, (string?)null, (DateTimeOffset?)clock.Now), (feed.Name, feed.Host, feed.EventCount, feed.Conflicts, feed.LastError, feed.LastSucceededAt));
            Assert.Equal((5, 15), (calendars.MaxFeeds, calendars.EveryMinutes));
            Assert.Equal(Airbnb, Assert.Single(fetcher.Asked));
            Assert.Equal([Jan(4), Jan(5), Jan(6), Jan(7), Jan(15), Jan(16)], await Nights());

            var blocks = (await Calendar()).Blocks;
            Assert.Equal([(Jan(4), Jan(8), 4, "Reserved", StayBlockSources.Feed, "Airbnb"), (Jan(15), Jan(17), 2, "Airbnb (Not available)", StayBlockSources.Feed, "Airbnb")],
                blocks.Select(b => (b.Start, b.End, b.Nights, b.Note!, b.Source, b.FeedName!)));
            Assert.All(blocks, b => Assert.Equal((feed.Id, (DateTimeOffset?)null), (b.FeedId!.Value, b.ConflictAt)));

            // A stay can't be made on those nights, and the owner can't open them by hand: they would only close again
            await Assert.ThrowsAsync<ConflictException>(() => OwnerBooks(Jan(6), Jan(9)));
            Assert.Equal(StayFeeds.FromFeed, (await Assert.ThrowsAsync<ConflictException>(() =>
                new DeleteStayBlockCommandHandler(host.Context).Handle(new DeleteStayBlockCommand(blocks[0].Id), default))).Message);
            // The day a channel's guest leaves, another can arrive
            Assert.Equal(StayBookingStatuses.Confirmed, (await OwnerBooks(Jan(8), Jan(10))).Status);
        }

        [Fact]
        public async Task An_address_that_cant_be_read_or_isnt_a_calendar_is_refused_with_the_reason_and_nothing_is_kept()
        {
            var validator = new AddStayFeedCommandValidator();
            Assert.Equal(StayFeedAddresses.NotPublic, Assert.Single(validator.Validate(new AddStayFeedCommand(propertyId, "Airbnb", "https://169.254.169.254/latest")).Errors).ErrorMessage);
            Assert.Equal(StayFeedAddresses.NotHttps, Assert.Single(validator.Validate(new AddStayFeedCommand(propertyId, "Airbnb", "http://www.airbnb.com/x.ics")).Errors).ErrorMessage);
            Assert.Equal(StayFeedAddresses.NotAnAddress, Assert.Single(validator.Validate(new AddStayFeedCommand(propertyId, "Airbnb", null)).Errors).ErrorMessage);
            Assert.False(validator.Validate(new AddStayFeedCommand(propertyId, "  ", Airbnb)).IsValid);
            Assert.False(validator.Validate(new AddStayFeedCommand(propertyId, new string('n', StayFeed.MaxNameLength + 1), Airbnb)).IsValid);
            Assert.True(validator.Validate(new AddStayFeedCommand(propertyId, "Airbnb", "webcal://www.airbnb.com/x.ics")).IsValid);
            // The address is the other site's secret: it is in no log line made from the command
            Assert.DoesNotContain("airbnb", new AddStayFeedCommand(propertyId, "Airbnb", Airbnb).ToString());

            fetcher.Answers[Airbnb] = "<html>Sign in</html>";
            var notCalendar = await Assert.ThrowsAsync<CustomValidationException>(() => Add("Airbnb", Airbnb));
            Assert.Equal(StayFeeds.NotACalendar, notCalendar.Errors[nameof(AddStayFeedCommand.Url)].Single());

            fetcher.Errors[Vrbo] = StayFeedFetcher.Refused(HttpStatusCode.Forbidden);
            var refused = await Assert.ThrowsAsync<CustomValidationException>(() => Add("Vrbo", Vrbo));
            Assert.Equal(StayFeedFetcher.Refused(HttpStatusCode.Forbidden), refused.Errors[nameof(AddStayFeedCommand.Url)].Single());

            Assert.Empty(await host.OtherContext().StayFeeds.ToListAsync());
            Assert.Empty(await host.OtherContext().StayBlocks.ToListAsync());
            Assert.Empty(await Nights());
        }

        [Fact]
        public async Task The_same_calendar_twice_a_sixth_one_and_the_propertys_own_address_are_each_refused()
        {
            fetcher.Default = Cal();
            await Add("Airbnb", Airbnb);
            Assert.Equal(StayFeeds.Twice, (await Assert.ThrowsAsync<CustomValidationException>(() => Add("Airbnb again", Airbnb))).Errors[nameof(AddStayFeedCommand.Url)].Single());

            var own = (await ResetAddress()).ExportUrl!;
            Assert.Contains("own calendar address", (await Assert.ThrowsAsync<CustomValidationException>(() => Add("Mine", own))).Errors[nameof(AddStayFeedCommand.Url)].Single());

            for (var i = 2; i <= StayFeed.MaxPerProperty; i++)
            {
                await Add("Site " + i, "https://calendar.example.org/feed-" + i + ".ics");
            }
            Assert.Equal(StayFeeds.TooMany, (await Assert.ThrowsAsync<ConflictException>(() => Add("One more", "https://calendar.example.org/feed-6.ics"))).Message);
            Assert.Equal(StayFeed.MaxPerProperty, await host.OtherContext().StayFeeds.CountAsync());
        }

        [Fact]
        public async Task Each_read_brings_the_blocks_level_with_the_calendar_whatever_changed_there_and_reading_twice_changes_nothing()
        {
            fetcher.Answers[Airbnb] = Cal(Ev("r1", "20270104", "20270108"), Ev("r2", "20270115", "20270117"), Ev("r3", "20270120", "20270122"));
            await Add("Airbnb", Airbnb);
            var first = await host.OtherContext().StayBlocks.OrderBy(b => b.Start).Select(b => b.StayBlockId).ToListAsync();

            Assert.Equal("1 read, 0 not read", await ReadAll());
            Assert.Equal("1 read, 0 not read", await ReadAll());
            Assert.Equal(first, await host.OtherContext().StayBlocks.OrderBy(b => b.Start).Select(b => b.StayBlockId).ToListAsync());
            Assert.Equal(8, (await Nights()).Count);

            // r1 was cancelled there, r2 was moved and made longer, r3 is as it was, r4 is new
            fetcher.Answers[Airbnb] = Cal(Ev("r2", "20270116", "20270119", "Moved"), Ev("r3", "20270120", "20270122"), Ev("r4", "20270125", "20270126"));
            clock.Now = clock.Now.AddMinutes(15);
            await ReadAll();

            Assert.Equal([Jan(16), Jan(17), Jan(18), Jan(20), Jan(21), Jan(25)], await Nights());
            var blocks = await host.OtherContext().StayBlocks.OrderBy(b => b.Start).ToListAsync();
            Assert.Equal([("r2", Jan(16), Jan(19), "Moved"), ("r3", Jan(20), Jan(22), "Reserved"), ("r4", Jan(25), Jan(26), "Reserved")],
                blocks.Select(b => (b.ExternalUid!, b.Start, b.End, b.Note!)));
            // The ones that stayed are the same rows as before
            Assert.Equal([first[1], first[2]], blocks.Take(2).Select(b => b.StayBlockId));
            var feed = await host.OtherContext().StayFeeds.SingleAsync();
            Assert.Equal((3, (DateTimeOffset?)clock.Now), (feed.EventCount, feed.LastSucceededAt));
            // The nights r1 had can be booked again
            Assert.Equal(StayBookingStatuses.Confirmed, (await OwnerBooks(Jan(4), Jan(8))).Status);
        }

        [Fact]
        public async Task Reservations_that_are_over_are_let_go_and_one_under_way_keeps_only_the_nights_still_to_come()
        {
            fetcher.Answers[Airbnb] = Cal(Ev("over", "20261218", "20261222"), Ev("under-way", "20261222", "20261227"), Ev("ahead", "20270104", "20270106"));

            var calendars = await Add("Airbnb", Airbnb);

            Assert.Equal(2, calendars.Feeds[0].EventCount);
            Assert.Equal([new DateOnly(2026, 12, 24), new DateOnly(2026, 12, 25), new DateOnly(2026, 12, 26), Jan(4), Jan(5)], await Nights());

            // Days later the one that was under way has ended: its block goes
            clock.Now = new DateTimeOffset(2026, 12, 28, 15, 0, 0, TimeSpan.Zero);
            await ReadAll();
            Assert.Equal("ahead", (await host.OtherContext().StayBlocks.SingleAsync()).ExternalUid);
            Assert.Equal([Jan(4), Jan(5)], await Nights());
        }

        [Fact]
        public async Task A_calendar_that_cant_be_read_changes_nothing_here_and_after_a_day_the_owner_is_told_once_until_it_works_again()
        {
            fetcher.Answers[Airbnb] = Cal(Ev("r1", "20270104", "20270108"));
            await Add("Airbnb", Airbnb);
            fetcher.Answers.Remove(Airbnb);
            fetcher.Errors[Airbnb] = StayFeedFetcher.Slow;

            clock.Now = clock.Now.AddHours(1);
            Assert.Equal("0 read, 1 not read", await ReadAll());

            // "We couldn't ask" is not "nothing is reserved": the nights stay closed
            Assert.Equal(4, (await Nights()).Count);
            var feed = await host.OtherContext().StayFeeds.SingleAsync();
            Assert.Equal((StayFeedFetcher.Slow, (DateTimeOffset?)clock.Now, true), (feed.LastError, feed.LastFetchedAt, feed.LastSucceededAt < feed.LastFetchedAt));
            Assert.Empty(sent);

            // A page that isn't a calendar (the other site's sign-in page, say) is the same
            fetcher.Errors.Remove(Airbnb);
            fetcher.Answers[Airbnb] = "<html>Sign in</html>";
            clock.Now = clock.Now.AddHours(StayFeeds.FailingHours);
            await ReadAll();
            await ReadAll();
            Assert.Equal(4, (await Nights()).Count);
            var mail = Assert.Single(sent);
            Assert.Equal(("owner@example.com", "Needs you: we can't read the Airbnb calendar for The Lake Cabin"), (mail.To, mail.Subject));
            Assert.Contains(StayFeeds.NotACalendar, mail.TextBody);
            Assert.Contains("a reservation made on Airbnb does not close those nights on your own site", mail.TextBody);
            Assert.DoesNotContain("0123456789abcdef", mail.TextBody + mail.HtmlBody);

            // It works again; and if it stops again later, they are told again
            fetcher.Answers[Airbnb] = Cal(Ev("r1", "20270104", "20270108"));
            await ReadAll();
            Assert.Null((await host.OtherContext().StayFeeds.SingleAsync()).LastError);
            fetcher.Answers.Remove(Airbnb);
            clock.Now = clock.Now.AddHours(StayFeeds.FailingHours + 1);
            await ReadAll();
            Assert.Equal(2, sent.Count);
        }

        [Fact]
        public async Task A_reservation_from_another_site_that_crosses_a_stay_booked_here_is_flagged_the_owner_is_told_once_and_nothing_is_cancelled()
        {
            var stay = await OwnerBooks(Jan(4), Jan(8));
            fetcher.Answers[Airbnb] = Cal(Ev("clash", "20270106", "20270110"), Ev("fine", "20270120", "20270122"));

            var calendars = await Add("Air<b>bnb</b>", Airbnb);

            Assert.Equal(1, calendars.Feeds[0].Conflicts);
            // The stay keeps its nights; the block takes the two that were free, so nobody else books them
            Assert.Equal([Jan(4), Jan(5), Jan(6), Jan(7), Jan(8), Jan(9), Jan(20), Jan(21)], await Nights());
            Assert.Equal(4, await host.OtherContext().StayNights.CountAsync(n => n.StayBookingId == stay.Id));
            Assert.Equal(StayBookingStatuses.Confirmed, (await host.OtherContext().StayBookings.SingleAsync()).Status);

            var mail = Assert.Single(sent);
            Assert.Equal("owner@example.com", mail.To);
            Assert.StartsWith("Needs you: The Lake Cabin is booked twice, ", mail.Subject);
            Assert.Contains("Ana Reyes, ", mail.TextBody);
            Assert.Contains($"booking {stay.Reference}", mail.TextBody);
            Assert.Contains("Nothing has been cancelled, and nobody has been told.", mail.TextBody);
            // The owner's own name for the calendar is encoded like anything else typed
            Assert.Contains("Air&lt;b&gt;bnb&lt;/b&gt;", mail.HtmlBody);
            Assert.DoesNotContain("<b>bnb", mail.HtmlBody);

            // The stay says so wherever the owner looks, and the block does too
            var calendar = await Calendar();
            Assert.Equal("Air<b>bnb</b>", Assert.Single(calendar.Bookings).ConflictsWith);
            Assert.Equal([true, false], calendar.Blocks.Select(b => b.ConflictAt != null));

            // Read again and again: told once
            await ReadAll();
            await ReadAll();
            Assert.Single(sent);

            // The stay goes (its nights given back, as a cancellation does). The next read gives the reservation the rest of its nights and clears the flag.
            var booked = await host.Context.StayBookings.SingleAsync();
            booked.Status = StayBookingStatuses.Cancelled;
            host.Context.StayNights.RemoveRange(await host.Context.StayNights.Where(n => n.StayBookingId == stay.Id).ToListAsync());
            await host.Context.SaveChangesAsync();
            await ReadAll();
            Assert.Equal([Jan(6), Jan(7), Jan(8), Jan(9), Jan(20), Jan(21)], await Nights());
            Assert.All(await host.OtherContext().StayBlocks.ToListAsync(), b => Assert.Equal(((DateTimeOffset?)null, (DateTimeOffset?)null), (b.ConflictAt, b.ConflictToldAt)));
            Assert.Equal(0, (await Calendars()).Feeds[0].Conflicts);
            Assert.All((await Calendar()).Blocks, b => Assert.Null(b.ConflictAt));
            Assert.Single(sent);
        }

        [Fact]
        public async Task Dates_the_owner_already_closed_themselves_are_not_a_double_booking_and_nobody_is_emailed()
        {
            await new CreateStayBlockCommandHandler(host.Context).Handle(new CreateStayBlockCommand(propertyId, Jan(4), Jan(8), "Airbnb guests"), default);
            fetcher.Answers[Airbnb] = Cal(Ev("same", "20270104", "20270108"));

            var calendars = await Add("Airbnb", Airbnb);

            Assert.Equal(0, calendars.Feeds[0].Conflicts);
            Assert.Empty(sent);
            Assert.Equal(4, (await Nights()).Count);
        }

        [Fact]
        public async Task Two_calendars_are_each_read_one_failing_doesnt_stop_the_other_and_removing_one_opens_only_its_own_nights()
        {
            fetcher.Answers[Airbnb] = Cal(Ev("a", "20270104", "20270108"));
            fetcher.Answers[Vrbo] = Cal(Ev("v", "20270110", "20270112"));
            await Add("Airbnb", Airbnb);
            var calendars = await Add("Vrbo", Vrbo);
            Assert.Equal(["Airbnb", "Vrbo"], calendars.Feeds.Select(f => f.Name).Order());

            fetcher.Throw = Airbnb;
            Assert.Equal("1 read, 1 not read", await ReadAll());
            fetcher.Throw = null;
            Assert.Equal(6, (await Nights()).Count);

            var airbnb = calendars.Feeds.Single(f => f.Name == "Airbnb").Id;
            var after = await new RemoveStayFeedCommandHandler(host.Context, Feeds()).Handle(new RemoveStayFeedCommand(airbnb), default);

            Assert.Equal("Vrbo", Assert.Single(after.Feeds).Name);
            Assert.Equal([Jan(10), Jan(11)], await Nights());
            Assert.Equal("v", (await host.OtherContext().StayBlocks.SingleAsync()).ExternalUid);
            await Assert.ThrowsAsync<NotFoundException>(() => new RemoveStayFeedCommandHandler(host.Context, Feeds()).Handle(new RemoveStayFeedCommand(airbnb), default));
        }

        [Fact]
        public async Task The_owner_can_have_a_calendar_read_now_and_sees_whether_it_could_be()
        {
            fetcher.Answers[Airbnb] = Cal();
            var id = (await Add("Airbnb", Airbnb)).Feeds[0].Id;
            fetcher.Answers[Airbnb] = Cal(Ev("new", "20270104", "20270106"));

            var read = await new ReadStayFeedCommandHandler(host.Context, Feeds()).Handle(new ReadStayFeedCommand(id), default);
            Assert.Equal((1, (string?)null), (read.Feeds[0].EventCount, read.Feeds[0].LastError));
            Assert.Equal(2, (await Nights()).Count);

            fetcher.Answers.Remove(Airbnb);
            fetcher.Errors[Airbnb] = StayFeedFetcher.Refused(HttpStatusCode.NotFound);
            var failed = await new ReadStayFeedCommandHandler(host.Context, Feeds()).Handle(new ReadStayFeedCommand(id), default);
            Assert.Equal((1, StayFeedFetcher.Refused(HttpStatusCode.NotFound)), (failed.Feeds[0].EventCount, failed.Feeds[0].LastError));
            Assert.Equal(2, (await Nights()).Count);
        }

        [Fact]
        public async Task A_calendar_whose_property_was_deleted_is_dropped_the_next_time_its_turn_comes()
        {
            fetcher.Answers[Airbnb] = Cal(Ev("a", "20270104", "20270108"));
            await Add("Airbnb", Airbnb);
            (await host.Context.StayProperties.SingleAsync()).IsDeleted = true;
            await host.Context.SaveChangesAsync();
            fetcher.Asked.Clear();

            await ReadAll();
            await ReadAll();

            Assert.Empty(fetcher.Asked);
            Assert.Empty(await host.OtherContext().StayFeeds.ToListAsync());
            Assert.Empty(await Nights());
        }

        // ---- What other sites read from us

        [Fact]
        public async Task A_propertys_own_address_lists_when_it_is_taken_and_nothing_about_who_by()
        {
            Assert.Null((await Calendars()).ExportUrl);
            Assert.Equal("The Lake Cabin", (await Calendars()).PropertyName);

            var url = (await ResetAddress()).ExportUrl!;
            var key = Regex.Match(url, @"^https://lake\.example\.com/api/stays/calendar/([A-Za-z0-9_-]{43})\.ics$").Groups[1].Value;
            Assert.NotEmpty(key);
            Assert.Equal(url, (await Calendars()).ExportUrl);

            var stay = await OwnerBooks(Jan(4), Jan(8), "Ana Reyes");
            await new CreateStayBlockCommandHandler(host.Context).Handle(new CreateStayBlockCommand(propertyId, Jan(10), Jan(12), "Roof repairs, call Sam"), default);
            fetcher.Answers[Airbnb] = Cal(Ev("theirs", "20270115", "20270117", "Reserved - Jordan"));
            await Add("Airbnb", Airbnb);

            var file = (await File(key)).Text;

            var read = StayCalendarReader.Read(file, NewYork);
            Assert.Equal([(Jan(4), Jan(8), "Reserved"), (Jan(10), Jan(12), "Not available"), (Jan(15), Jan(17), "Not available")], read.Events.Select(e => (e.Start, e.End, e.Summary!)));
            Assert.StartsWith(stay.Id.ToString("N") + "@", read.Events[0].Uid);
            foreach (var secret in new[] { "Ana", "Reyes", "ana@example.com", "Roof", "Sam", "Jordan", stay.Reference, "airbnb" })
            {
                Assert.DoesNotContain(secret, file, StringComparison.OrdinalIgnoreCase);
            }

            // Once it is over, a stay is no longer listed
            clock.Now = new DateTimeOffset(2027, 1, 14, 15, 0, 0, TimeSpan.Zero);
            Assert.Equal([Jan(15)], StayCalendarReader.Read((await File(key)).Text, NewYork).Events.Select(e => e.Start));
        }

        [Fact]
        public async Task A_new_address_stops_the_old_one_working_and_a_key_that_isnt_one_finds_nothing()
        {
            var first = Key((await ResetAddress()).ExportUrl!);
            Assert.StartsWith("BEGIN:VCALENDAR", (await File(first)).Text);

            var second = Key((await ResetAddress()).ExportUrl!);

            Assert.NotEqual(first, second);
            await Assert.ThrowsAsync<NotFoundException>(() => File(first));
            Assert.StartsWith("BEGIN:VCALENDAR", (await File(second)).Text);
            await Assert.ThrowsAsync<NotFoundException>(() => File(null));
            await Assert.ThrowsAsync<NotFoundException>(() => File("short"));
            await Assert.ThrowsAsync<NotFoundException>(() => File(Elysian.Application.Features.Payments.BookingLinkTokens.New()));
            Assert.Equal(nameof(GetStayCalendarFileQuery), new GetStayCalendarFileQuery(second).ToString());
        }

        [Fact]
        public void The_job_that_reads_calendars_is_in_the_catalog_for_stays_sites_only()
        {
            var job = TenantJobCatalog.Find(TenantJobCatalog.StayFeeds)!;

            Assert.Equal(ModuleNames.Stays, job.Module);
            Assert.IsType<ReadStayFeedsCommand>(job.CreateRequest());
        }

        // ---- Helpers

        private static string Cal(params string[] events) => "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Test//EN\r\n" + string.Concat(events) + "END:VCALENDAR\r\n";

        private static string Ev(string uid, string start, string end, string summary = "Reserved") =>
            $"BEGIN:VEVENT\r\nUID:{uid}\r\nDTSTART;VALUE=DATE:{start}\r\nDTEND;VALUE=DATE:{end}\r\nSUMMARY:{summary}\r\nEND:VEVENT\r\n";

        private static string Key(string url) => Regex.Match(url, @"/calendar/([A-Za-z0-9_-]{43})\.ics$").Groups[1].Value;

        private StayFeeds Feeds(ElysianContext? context = null)
        {
            var on = context ?? host.Context;
            var mailer = new BookingMailer(on, email.Object, new FixedTenantSettings<BookingSettings>(new BookingSettings()),
                new FixedTenantSettings<ResendSettings>(new ResendSettings { ToEmailAddress = "owner@example.com" }), NullLogger<BookingMailer>.Instance);
            return new StayFeeds(on, fetcher, mailer, clock, NullLogger<StayFeeds>.Instance);
        }

        private Task<StayCalendarsModel> Add(string name, string url) => new AddStayFeedCommandHandler(host.Context, Feeds()).Handle(new AddStayFeedCommand(propertyId, name, url), default);

        private Task<StayCalendarsModel> Calendars()
        {
            var context = host.OtherContext();
            return new GetStayCalendarsQueryHandler(context, Feeds(context)).Handle(new GetStayCalendarsQuery(propertyId), default);
        }

        private Task<StayCalendarsModel> ResetAddress() =>
            new ResetStayCalendarAddressCommandHandler(host.Context, Feeds()).Handle(new ResetStayCalendarAddressCommand(propertyId), default);

        private Task<string> ReadAll() =>
            new ReadStayFeedsCommandHandler(host.Context, Feeds(), NullLogger<ReadStayFeedsCommandHandler>.Instance).Handle(new ReadStayFeedsCommand(), default);

        private Task<StayCalendarFile> File(string? key) => new GetStayCalendarFileQueryHandler(host.OtherContext(), clock).Handle(new GetStayCalendarFileQuery(key), default);

        private Task<StayCalendarModel> Calendar() =>
            new GetStayCalendarQueryHandler(host.OtherContext(), clock).Handle(new GetStayCalendarQuery(propertyId, new DateOnly(2026, 12, 20), Jan(31)), default);

        private Task<StayBookingModel> OwnerBooks(DateOnly checkIn, DateOnly checkOut, string guest = "Ana Reyes") =>
            new CreateOwnerStayBookingCommandHandler(host.Context, clock).Handle(
                new CreateOwnerStayBookingCommand(propertyId, checkIn, checkOut, 2, guest, "ana@example.com", null, null), default);

        private async Task<List<DateOnly>> Nights() => await host.OtherContext().StayNights.OrderBy(n => n.Night).Select(n => n.Night).ToListAsync();

        private static StayFeedFetcher Fetcher(Answers answers) => new(new HttpClient(answers), NullLogger<StayFeedFetcher>.Instance);

        private static HttpResponseMessage Text(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "text/calendar") };

        private static HttpResponseMessage Redirect(string to) => new(HttpStatusCode.Found) { Headers = { Location = new Uri(to, UriKind.RelativeOrAbsolute) } };

        /// <summary>Stands where the network would be: every request is kept, and answered as the test says</summary>
        private sealed class Answers(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
        {
            public List<HttpRequestMessage> Requests { get; } = [];

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Requests.Add(request);
                return Task.FromResult(answer(request));
            }
        }

        /// <summary>Hands over calendars by address without going anywhere</summary>
        private sealed class FakeFetcher : IStayFeedFetcher
        {
            public Dictionary<string, string> Answers { get; } = [];
            public Dictionary<string, string> Errors { get; } = [];
            public string? Default { get; set; }
            public string? Throw { get; set; }
            public List<string> Asked { get; } = [];

            public Task<StayFeedFetch> FetchAsync(string url, CancellationToken cancellationToken = default)
            {
                Asked.Add(url);
                if (url == Throw)
                {
                    throw new InvalidOperationException("something nobody planned for");
                }
                return Task.FromResult(Errors.TryGetValue(url, out var error) ? new StayFeedFetch(null, error)
                    : Answers.TryGetValue(url, out var text) ? new StayFeedFetch(text, null)
                    : Default != null ? new StayFeedFetch(Default, null)
                    : new StayFeedFetch(null, StayFeeds.Unreachable));
            }
        }

        private sealed class Clock(DateTimeOffset now) : TimeProvider
        {
            public DateTimeOffset Now { get; set; } = now;

            public override DateTimeOffset GetUtcNow() => Now;
        }
    }
}
