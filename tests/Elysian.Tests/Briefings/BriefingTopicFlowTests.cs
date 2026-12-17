using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Briefings;
using Elysian.Application.Features.Briefings.Commands;
using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Briefings.Queries;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Domain.Data;
using Elysian.Domain.Responses.Finnhub;
using Elysian.Infrastructure.Assistant;
using Elysian.Infrastructure.Services.Market;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Assistant;
using Elysian.Tests.Investments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Elysian.Tests.Briefings.BriefingKit;

namespace Elysian.Tests.Briefings
{
    // ---- The Topics panel on the Briefings page

    public sealed class TopicRequestTests : IDisposable
    {
        private const string Person = TopicKit.Person;

        /// <summary>Friday, January 15, 2027, 10 AM in New York: the next Friday run is the 22nd</summary>
        private readonly BriefingClock clock = new(new DateTimeOffset(2027, 1, 15, 15, 0, 0, TimeSpan.Zero));
        private static readonly DateTimeOffset NextFriday = TopicKit.FridayDue.AddDays(7);

        private readonly TestHost host;
        private readonly QuerySender sender = new();
        private readonly FakeFinnhub finnhub = new();
        private readonly TopicWebSearch web = new();
        private readonly BriefingSettings person = TopicKit.Settings();

        public TopicRequestTests()
        {
            host = new TestHost(TestHost.Principal(Person, "pat"), clock: clock);
            var user = TestHost.User(1, Person, "pat");
            user.Email = TopicKit.Address;
            host.Context.Users.Add(user);
            host.Context.BriefingSettings.Add(person);
            host.Context.SaveChanges();
            sender.Answer<GetInvestmentsQuery, InvestmentsModel>(_ => Portfolio());
            sender.Answer<GetBriefingFactsQuery, BriefingFacts>(q => TopicKit.CpiFacts(q.Today));
            sender.Answer<SearchFilingsQuery, FilingSearchModel>(q => TopicKit.Passages(q.Symbol));
            sender.Answer<GetInvestmentNewsQuery, NewsModel>(_ => new NewsModel());
            finnhub.Profiles["ACMT"] = new FinnhubProfile { Name = "Acme Tools Inc.", Industry = "Machinery", Ticker = "ACMT" };
            finnhub.Profiles["BRCH"] = new FinnhubProfile { Name = "Birch Foods Co.", Industry = "Food Products", Ticker = "BRCH" };
            finnhub.Profiles["CDRW"] = new FinnhubProfile { Name = "Cedarwood Labs", Industry = "Semiconductors", Ticker = "CDRW" };
        }

        public void Dispose() => host.Dispose();

        private TopicPages Pages(IAssistantModel? model = null)
        {
            var settings = TopicKit.Host();
            var builder = new BriefingBuilder(host.Context, settings);
            var briefings = new BriefingPages(host.Context, host.ClaimsPrincipalAccessor, builder, Options.Create(new BriefingsSettings { Tenants = ["test"] }),
                host.TenantAccessor, clock);
            var platform = MarketTestKit.Platform();
            var market = new MarketDataService(platform, finnhub, new MarketApiLimiter(platform, clock), clock, NullLogger<MarketDataService>.Instance);
            return new TopicPages(host.Context, host.ClaimsPrincipalAccessor, briefings, sender, market, settings, builder, clock, Reader(model), web);
        }

        private TopicReader? Reader(IAssistantModel? model) =>
            model == null ? null : new TopicReader(host.Context, model, TopicKit.Host(), clock, NullLogger<TopicReader>.Instance);

        private TopicRunner Runner(IAssistantModel? model)
        {
            var settings = TopicKit.Host();
            return new TopicRunner(host.Context, new BriefingBuilder(host.Context, settings), settings, clock, NullLogger<TopicRunner>.Instance, model, web);
        }

        private Task<TopicModel> AddAsync(string key) =>
            new AddReadyBriefingTopicCommandHandler(host.Context, Pages(), clock).Handle(new AddReadyBriefingTopicCommand(key), default);

        private Task<TopicModel> ReadAsync(string words, IAssistantModel model) =>
            new ReadBriefingTopicCommandHandler(host.Context, Pages(model), clock, Reader(model)).Handle(new ReadBriefingTopicCommand(words), default);

        private Task<TopicModel> StartAsync(int id) =>
            new StartBriefingTopicCommandHandler(host.Context, Pages(), clock).Handle(new StartBriefingTopicCommand(id), default);

        private Task<TopicModel> PauseAsync(int id, bool paused) =>
            new PauseBriefingTopicCommandHandler(host.Context, Pages(), clock).Handle(new PauseBriefingTopicCommand(id, paused), default);

        private Task<TopicModel> SaveAsync(SaveBriefingTopicCommand command) =>
            new SaveBriefingTopicCommandHandler(host.Context, Pages(), clock).Handle(command, default);

        private Task<BriefingTopicsModel> ListAsync(IAssistantModel? model = null) =>
            new GetBriefingTopicsQueryHandler(Pages(model)).Handle(new GetBriefingTopicsQuery(), default);

        private Task<PastBriefingModel> RunAsync(int id, bool preview, IAssistantModel? model = null) =>
            new RunBriefingTopicCommandHandler(host.Context, Pages(), sender, clock, Runner(model)).Handle(new RunBriefingTopicCommand(id, preview), default);

        private static string Json(TopicReading reading) => JsonSerializer.Serialize(reading);

        [Fact]
        public async Task A_ready_made_topic_is_added_as_a_draft_then_started_paused_and_deleted()
        {
            var added = await AddAsync("ai-chips");

            Assert.Equal((TopicStates.Draft, (DateTimeOffset?)null), (added.State, added.NextRunAt));
            Assert.Equal(["CDRW"], added.Reading.Follows);
            Assert.Equal([new TopicStockModel("CDRW", "Cedarwood Labs", false)], added.Stocks);
            Assert.Contains("Web search: \"AI chip export controls rule\"", added.Plain);
            await Assert.ThrowsAsync<ConflictException>(() => AddAsync("ai-chips"));
            await Assert.ThrowsAsync<NotFoundException>(() => AddAsync("horoscopes"));

            var started = await StartAsync(added.Id);
            Assert.Equal((TopicStates.On, (DateTimeOffset?)NextFriday), (started.State, started.NextRunAt));

            var paused = await PauseAsync(added.Id, true);
            Assert.Equal((TopicStates.Paused, TopicPauses.You, (DateTimeOffset?)null), (paused.State, paused.PausedReason, paused.NextRunAt));
            var again = await PauseAsync(added.Id, false);
            Assert.Equal((TopicStates.On, (string?)null, (DateTimeOffset?)NextFriday), (again.State, again.PausedReason, again.NextRunAt));

            var list = await ListAsync();
            Assert.Single(list.Topics);
            var chips = list.ReadyMade.Single(r => r.Key == "ai-chips");
            Assert.True(chips.Added && chips.Web);
            Assert.Equal("Weekly on Friday", chips.When);
            Assert.True(list.CanEmail && list.WebSearch && list.BriefingsOn);
            Assert.Equal((false, TopicReader.Problems.Off), (list.CanRead, list.CantRead));

            var after = await new DeleteBriefingTopicCommandHandler(host.Context, Pages()).Handle(new DeleteBriefingTopicCommand(added.Id), default);
            Assert.Empty(after.Topics);
            Assert.DoesNotContain(after.ReadyMade, r => r.Added);
        }

        [Fact]
        public async Task On_the_page_a_topic_can_only_be_narrowed()
        {
            var added = await AddAsync("earnings-season");
            Assert.Equal(["@held"], added.Reading.Follows);
            Assert.Equal([TopicSources.Saved, TopicSources.Filings], added.Reading.Sources);

            var wider = await Assert.ThrowsAsync<ConflictException>(() => SaveAsync(new SaveBriefingTopicCommand(added.Id, Follows: ["ACMT"])));
            Assert.Equal(SaveBriefingTopicCommandHandler.OnlyNarrow, wider.Message);
            await Assert.ThrowsAsync<ConflictException>(() => SaveAsync(new SaveBriefingTopicCommand(added.Id, SearchTerms: ["anything"])));
            // Taking every source away leaves nothing to read, even with the topic's facts
            await Assert.ThrowsAsync<ConflictException>(() => SaveAsync(new SaveBriefingTopicCommand(added.Id, Sources: [])));

            var narrowed = await SaveAsync(new SaveBriefingTopicCommand(added.Id, Title: "Results season", Sources: [TopicSources.Saved],
                Every: TopicEvery.Month, Day: "mon", OwnEmail: true));
            Assert.Equal(("Results season", TopicEvery.Month, "mon", true), (narrowed.Reading.Title, narrowed.Reading.Every, narrowed.Reading.Day, narrowed.Reading.OwnEmail));
            Assert.Equal([TopicSources.Saved], narrowed.Reading.Sources);
            Assert.Empty(narrowed.Reading.FilingTerms);

            // A field not sent is left as it was
            var same = await SaveAsync(new SaveBriefingTopicCommand(added.Id));
            Assert.Equal(Json(narrowed.Reading), Json(same.Reading));
        }

        [Fact]
        public async Task A_topic_in_the_persons_own_words_is_read_checked_and_kept_as_a_draft_with_what_it_cost()
        {
            var model = new WriterModel("""
            {
              "title": "Export rules for chips", "question": "What do chip companies say about export rules?",
              "follows": ["CDRW", "NVXQ"], "why": "You watch Cedarwood Labs.", "facts": [], "sources": ["filings", "web"],
              "filing_terms": ["export controls"], "search_terms": ["AI chip export controls rule", "Cedarwood Labs export license"],
              "important_if": ["a new rule"], "ignore": [], "every": "week", "day": "thu"
            }
            """);

            var topic = await ReadAsync("What are chip companies saying about export rules? See https://example.com/x", model);

            Assert.Equal((TopicStates.Draft, "What are chip companies saying about export rules? See"), (topic.State, topic.Words));
            Assert.Equal(["CDRW"], topic.Reading.Follows);
            Assert.Equal(["AI chip export controls rule"], topic.Reading.SearchTerms);
            Assert.Equal(("thu", false), (topic.Reading.Day, topic.Reading.OwnEmail));
            Assert.Equal(2, topic.LeftOut.Count);
            Assert.Contains(topic.LeftOut, l => l.StartsWith("NVXQ isn't a stock you hold or watch", StringComparison.Ordinal));
            Assert.Contains(topic.LeftOut, l => l.Contains("it names CDRW"));

            // The model saw the words and the stocks' names and industries, never an amount, and had no tools
            var request = Assert.Single(model.Requests);
            Assert.Empty(request.Tools);
            Assert.Equal(TopicReader.Prompt, request.System);
            var sent = ((UserText)request.Messages[0]).Text;
            Assert.Contains("What are chip companies saying about export rules?", sent);
            Assert.Contains("Semiconductors", sent);
            Assert.DoesNotContain("5000", sent);
            Assert.DoesNotContain("4000", sent);
            Assert.DoesNotContain("example.com", sent);

            var usage = Assert.Single(host.Context.BriefingUsage);
            Assert.Equal((TopicReader.UsageKind, (int?)topic.Id, BriefingUsageOutcomes.Written), (usage.Kind, usage.TopicId, usage.Outcome));
            var list = await ListAsync(model);
            Assert.True(list.CanRead);
            Assert.Equal(decimal.Round(usage.Cost, 2, MidpointRounding.AwayFromZero), list.Topics.Single().MonthCost);
        }

        [Fact]
        public async Task A_reading_the_model_refuses_keeps_its_cost_and_saves_no_topic_and_with_writing_off_none_is_asked()
        {
            var model = new WriterModel(ModelStop.Refusal);

            var refused = await Assert.ThrowsAsync<ConflictException>(() => ReadAsync("Something about rates", model));

            Assert.Equal(TopicReader.Problems.Refused, refused.Message);
            Assert.Equal(BriefingUsageOutcomes.Refused, (await host.Context.BriefingUsage.SingleAsync()).Outcome);
            Assert.Empty(host.Context.BriefingTopics);

            person.AiWriting = false;
            await host.Context.SaveChangesAsync();
            var off = await Assert.ThrowsAsync<ConflictException>(() => ReadAsync("Something about rates", model));
            Assert.Equal(TopicReader.Problems.Off, off.Message);
            Assert.Single(model.Requests);
            Assert.False((await ListAsync(model)).CanRead);
        }

        [Fact]
        public async Task A_person_keeps_their_last_three_drafts_and_has_at_most_ten_topics()
        {
            foreach (var key in new[] { "fed-rates", "inflation", "jobs", "insiders" })
            {
                await AddAsync(key);
                clock.Now = clock.Now.AddMinutes(1);
            }
            Assert.Equal(["inflation", "insiders", "jobs"], (await host.Context.BriefingTopics.Select(t => t.ReadyMade!).ToListAsync()).Order());

            var draft = (await ListAsync()).Topics.First();
            for (var i = 0; i < BriefingTopic.MostPerPerson; i++)
            {
                host.Context.BriefingTopics.Add(TopicKit.Topic(TopicKit.Inflation with { Title = $"Topic {i + 1}" }));
            }
            await host.Context.SaveChangesAsync();
            Assert.Equal("You have 10 topics, the most. Delete one to add another.", (await Assert.ThrowsAsync<ConflictException>(() => AddAsync("energy"))).Message);
            Assert.Equal("You can have 10 topics. Delete one to start this one.", (await Assert.ThrowsAsync<ConflictException>(() => StartAsync(draft.Id))).Message);
        }

        [Fact]
        public async Task Another_persons_topic_is_never_found()
        {
            var theirs = TopicKit.Topic(TopicKit.Inflation);
            theirs.UserId = "person-2";
            host.Context.BriefingTopics.Add(theirs);
            await host.Context.SaveChangesAsync();

            await Assert.ThrowsAsync<NotFoundException>(() => PauseAsync(theirs.BriefingTopicId, true));
            await Assert.ThrowsAsync<NotFoundException>(() => RunAsync(theirs.BriefingTopicId, preview: true));
            await Assert.ThrowsAsync<NotFoundException>(() => new DeleteBriefingTopicCommandHandler(host.Context, Pages()).Handle(new DeleteBriefingTopicCommand(theirs.BriefingTopicId), default));
            Assert.Empty((await ListAsync()).Topics);
        }

        [Fact]
        public async Task A_preview_keeps_nothing_and_run_now_counts_on_the_page_without_an_email()
        {
            var draft = await AddAsync("inflation");
            await Assert.ThrowsAsync<ConflictException>(() => RunAsync(draft.Id, preview: false));

            var preview = await RunAsync(draft.Id, preview: true, new TopicWriterModel(TopicWriterModel.Echo));

            Assert.Equal((BriefingKinds.TopicPreview, BriefingStates.OnPage, 1), (preview.Kind, preview.State, preview.Items));
            Assert.NotNull(preview.Id);
            var kept = await host.Context.BriefingTopics.AsNoTracking().SingleAsync();
            Assert.Equal(("{}", (DateTimeOffset?)null), (kept.Seen, kept.LastRunAt));

            await StartAsync(draft.Id);
            clock.Now = clock.Now.AddMinutes(1);
            var run = await RunAsync(draft.Id, preview: false, new TopicWriterModel(TopicWriterModel.Echo));

            Assert.Equal((BriefingKinds.Topic, BriefingStates.OnPage, 1), (run.Kind, run.State, run.Items));
            var row = await host.Context.Briefings.AsNoTracking().SingleAsync(b => b.PublicId == run.Id);
            Assert.False(row.ToEmail);
            Assert.Contains("T", row.Period);
            kept = await host.Context.BriefingTopics.AsNoTracking().SingleAsync();
            Assert.Equal(clock.Now, kept.LastRunAt);
            Assert.Contains("cpi:2027-01-13", kept.Seen);
            Assert.Equal(NextFriday, kept.NextRunAt);
            // Seen on the page, so the next digest doesn't carry it
            Assert.Empty(await new BriefingBuilder(host.Context, TopicKit.Host()).TopicUpdatesAsync(Person, clock.Now, default));
            var listed = (await ListAsync()).Topics.Single();
            Assert.Equal(run.Id, listed.Runs.Single().Id);
            Assert.Equal(("Jan 15: 1 new", run.Id), (listed.LastRun, listed.LastRunId));
        }

        [Fact]
        public async Task A_person_can_run_topics_from_the_page_ten_times_a_day()
        {
            var draft = await AddAsync("jobs");
            for (var i = 0; i < RunBriefingTopicCommandHandler.MostADay; i++)
            {
                await RunAsync(draft.Id, preview: true);
                clock.Now = clock.Now.AddSeconds(1);
            }

            await Assert.ThrowsAsync<TooManyRequestsException>(() => RunAsync(draft.Id, preview: true));
        }

        [Fact]
        public async Task An_item_in_a_topic_update_can_be_marked()
        {
            var added = await AddAsync("inflation");
            await StartAsync(added.Id);
            var run = await RunAsync(added.Id, preview: false, new TopicWriterModel(TopicWriterModel.Echo));
            var marks = new MarkBriefingItemCommandHandler(host.Context, host.ClaimsPrincipalAccessor, clock);

            Assert.Equal([new BriefingMarkModel(1, false)], await marks.Handle(new MarkBriefingItemCommand(run.Id!, 1, false), default));

            var mark = await host.Context.BriefingFeedback.SingleAsync();
            Assert.Equal((BriefingKinds.Topic, (string?)null), (mark.Section, mark.Symbol));
            await Assert.ThrowsAsync<NotFoundException>(() => marks.Handle(new MarkBriefingItemCommand(run.Id!, 2, true), default));
        }
    }

    // ---- The sweep: topics on their days, their emails, and the digest that carries them

    public sealed class TopicSweepTests : IDisposable
    {
        private const string Person = TopicKit.Person;
        private static readonly DateTimeOffset Due = TopicKit.FridayDue;

        private readonly BriefingClock clock = new(TopicKit.FridayDue.AddMinutes(-60));
        private readonly TestHost host;
        private readonly QuerySender sender = new();
        private readonly FakePersonScope scope;
        private readonly BriefingEmails emails = new();
        private readonly LineLogger log = new();
        private readonly BriefingSettings person = TopicKit.Settings();
        private Func<GetBriefingFactsQuery, BriefingFacts> facts = q => TopicKit.CpiFacts(q.Today);

        public TopicSweepTests()
        {
            host = new TestHost(clock: clock);
            scope = new FakePersonScope(sender);
            sender.Answer<GetInvestmentsQuery, InvestmentsModel>(_ => Portfolio());
            sender.Answer<GetBriefingFactsQuery, BriefingFacts>(q => facts(q));
            var user = TestHost.User(1, Person, "pat");
            user.Email = TopicKit.Address;
            host.Context.Users.Add(user);
            // The digest reads only filings, and there are none: apart from topics it has nothing to say
            person.Sections = BriefingSections.Join([BriefingSections.Filings]);
            host.Context.BriefingSettings.Add(person);
            host.Context.SaveChanges();
        }

        public void Dispose() => host.Dispose();

        private BriefingTopic AddTopic(TopicReading reading)
        {
            var topic = TopicKit.Topic(reading);
            topic.NextRunAt = Due;
            host.Context.BriefingTopics.Add(topic);
            host.Context.SaveChanges();
            return topic;
        }

        private async Task SweepAsync(DateTimeOffset at)
        {
            clock.Now = at;
            var settings = TopicKit.Host();
            var builder = new BriefingBuilder(host.Context, settings);
            var runner = new TopicRunner(host.Context, builder, settings, clock, NullLogger<TopicRunner>.Instance,
                new TopicWriterModel(TopicWriterModel.Echo), new TopicWebSearch());
            await new SendDueBriefingsCommandHandler(host.Context, builder, scope, emails, Options.Create(new BriefingsSettings { Tenants = ["test"] }),
                host.TenantAccessor, clock, new Logger<SendDueBriefingsCommandHandler>(new LoggerFactory([log])), runner).Handle(new SendDueBriefingsCommand(), default);
        }

        private Task<Briefing> TopicRowAsync(BriefingTopic topic) => host.Context.Briefings.AsNoTracking()
            .SingleAsync(b => b.Kind == BriefingKinds.Topic && b.Period == SendDueBriefingsCommandHandler.TopicPeriod(topic.BriefingTopicId, TopicKit.Friday15));

        private Task<Briefing> DigestAsync(DateOnly day) => host.Context.Briefings.AsNoTracking()
            .SingleAsync(b => b.Kind == BriefingKinds.Digest && b.Period == day.ToString("yyyy-MM-dd"));

        [Fact]
        public async Task A_topic_runs_an_hour_before_its_time_as_the_person_and_the_digest_carries_its_update_once()
        {
            var topic = AddTopic(TopicKit.Inflation);

            await SweepAsync(Due.AddMinutes(-61));
            Assert.Empty(host.Context.Briefings);

            await SweepAsync(Due.AddMinutes(-60));
            var row = await TopicRowAsync(topic);
            Assert.Equal((BriefingStates.Ready, false, 1), (row.State, row.ToEmail, row.ItemCount));
            Assert.Equal([Person], scope.Subjects.Distinct());
            var saved = await host.Context.BriefingTopics.AsNoTracking().SingleAsync();
            Assert.Equal(((DateTimeOffset?)Due.AddDays(7), (DateTimeOffset?)Due.AddMinutes(-60)), (saved.NextRunAt, saved.LastRunAt));

            // The digest built half an hour before its time carries the update, and goes at its time
            await SweepAsync(Due.AddMinutes(-29));
            await SweepAsync(Due.AddMinutes(1));

            var email = Assert.Single(emails.Sent);
            Assert.Equal("Market briefing · Fri, Jan 15 · 1 topic update", email.Subject);
            Assert.Contains("Your topics", email.TextBody);
            Assert.Contains("Inflation · 1 new", email.TextBody);
            Assert.Contains($"Read the update: https://example.com/markets/briefings/{row.PublicId}", email.TextBody);
            Assert.Equal(BriefingStates.OnPage, (await TopicRowAsync(topic)).State);
            Assert.Equal(BriefingStates.Sent, (await DigestAsync(TopicKit.Friday15)).State);
            Assert.Contains($"topic-run:{row.PublicId}", await host.Context.BriefingSent.Select(s => s.EventKey).ToListAsync());

            // The next digest (Tuesday: Monday is a market holiday) doesn't carry it again: with nothing else, there's none
            await SweepAsync(new DateTimeOffset(2027, 1, 19, 12, 1, 0, TimeSpan.Zero));
            Assert.Equal(BriefingStates.Skipped, (await DigestAsync(new DateOnly(2027, 1, 19))).State);
            Assert.Single(emails.Sent);
        }

        [Fact]
        public async Task A_topic_with_its_own_email_goes_at_its_time_and_its_stop_link_moves_it_into_the_digest()
        {
            var topic = AddTopic(TopicKit.Inflation with { OwnEmail = true });

            await SweepAsync(Due.AddMinutes(-60));
            var row = await TopicRowAsync(topic);
            Assert.Equal((BriefingStates.Ready, true), (row.State, row.ToEmail));
            await SweepAsync(Due.AddMinutes(-29));
            await SweepAsync(Due.AddMinutes(1));

            var email = Assert.Single(emails.Sent);
            Assert.Equal("Topic update · Inflation · 1 new", email.Subject);
            Assert.Equal($"briefing-{row.PublicId}", email.IdempotencyKey);
            Assert.Equal(BriefingStates.Sent, (await TopicRowAsync(topic)).State);
            // Not carried as well: the digest had nothing else, so there was none
            Assert.Equal(BriefingStates.Skipped, (await DigestAsync(TopicKit.Friday15)).State);

            // Its stop link moves every topic with its own email into the digest; the digest's own email stays on
            var link = email.Headers!["List-Unsubscribe"];
            var token = link[(link.LastIndexOf('/') + 1)..^1];
            Assert.Equal(new BriefingStopModel(BriefingKinds.Topic, false), await new CheckBriefingStopQueryHandler(host.Context).Handle(new CheckBriefingStopQuery(token), default));
            Assert.Equal(new BriefingStopModel(BriefingKinds.Topic, true), await new StopBriefingsCommandHandler(host.Context, clock).Handle(new StopBriefingsCommand(token), default));
            Assert.False((await host.Context.BriefingTopics.AsNoTracking().SingleAsync()).OwnEmail);
            Assert.True((await host.Context.BriefingSettings.AsNoTracking().SingleAsync()).EmailOn);
        }

        [Fact]
        public async Task A_topic_paused_after_its_run_isnt_emailed_or_carried()
        {
            var topic = AddTopic(TopicKit.Inflation with { OwnEmail = true });
            await SweepAsync(Due.AddMinutes(-60));
            var tracked = await host.Context.BriefingTopics.SingleAsync();
            tracked.State = TopicStates.Paused;
            tracked.PausedReason = TopicPauses.You;
            tracked.NextRunAt = null;
            await host.Context.SaveChangesAsync();

            await SweepAsync(Due.AddMinutes(1));

            Assert.Empty(emails.Sent);
            var row = await TopicRowAsync(topic);
            Assert.Equal((BriefingStates.Skipped, BriefingReasons.TurnedOff), (row.State, row.Reason));
            Assert.Empty(await new BriefingBuilder(host.Context, TopicKit.Host()).TopicUpdatesAsync(Person, clock.Now, default));
        }

        [Fact]
        public async Task A_run_with_nothing_new_sends_nothing_and_a_topic_waits_while_briefings_are_off()
        {
            facts = q => TopicKit.Quiet(q.Today);
            var topic = AddTopic(TopicKit.Inflation);

            await SweepAsync(Due.AddMinutes(-60));

            var row = await TopicRowAsync(topic);
            Assert.Equal((BriefingStates.Skipped, BriefingReasons.NothingNew), (row.State, row.Reason));
            var saved = await host.Context.BriefingTopics.AsNoTracking().SingleAsync();
            Assert.Equal((1, (DateTimeOffset?)Due.AddDays(7)), (saved.EmptyRuns, saved.NextRunAt));
            Assert.Contains(log.Lines, l => l.Contains("topics 0, nothing new 1"));

            // Briefings off: its next time is passed over, and nothing runs
            person.On = false;
            await host.Context.SaveChangesAsync();
            await SweepAsync(Due.AddDays(7).AddMinutes(-60));
            Assert.Equal(1, await host.Context.Briefings.CountAsync(b => b.Kind == BriefingKinds.Topic));
            Assert.Equal(Due.AddDays(14), (await host.Context.BriefingTopics.AsNoTracking().SingleAsync()).NextRunAt);
        }

        [Fact]
        public async Task A_sweep_runs_at_most_three_topics_and_the_rest_wait_for_the_next()
        {
            for (var i = 0; i < SendDueBriefingsCommandHandler.MostTopicRuns + 1; i++) AddTopic(TopicKit.Inflation with { Title = $"Inflation {i + 1}" });

            await SweepAsync(Due.AddMinutes(-60));
            Assert.Equal(3, await host.Context.Briefings.CountAsync(b => b.Kind == BriefingKinds.Topic));

            await SweepAsync(Due.AddMinutes(-55));
            Assert.Equal(4, await host.Context.Briefings.CountAsync(b => b.Kind == BriefingKinds.Topic));
        }
    }

    // ---- propose_topic in the drawer

    public sealed class TopicProposeTests : IDisposable
    {
        private const string Person = TopicKit.Person;
        private readonly BriefingClock clock = new(BriefingAskKit.WednesdayMorning);
        private readonly TestHost host;
        private readonly QuerySender sender = new();
        private readonly AssistantTools tools;

        private const string Chips = """
            {
              "title": "AI chips and export rules", "question": "What's new on export rules for AI chips?", "follows": ["CDRW"],
              "sources": ["filings", "web"], "filing_terms": ["export controls"], "search_terms": ["AI chip export controls rule"], "every": "week", "day": "thu"
            }
            """;

        public TopicProposeTests()
        {
            host = new TestHost(TestHost.Principal(Person, "pat"), clock: clock);
            sender.Answer<GetInvestmentsQuery, InvestmentsModel>(_ => BriefingAskKit.Now());
            tools = new AssistantTools(host.Context, null!, null!, null!, null!, clock, null, null, sender, new MarketToolTests.MarketModules());
        }

        public void Dispose() => host.Dispose();

        private Task<ToolOutcome> Run(string input, PlannerScope? scope = null) =>
            tools.RunAsync(Person, BriefingAskKit.Wednesday, new ModelToolCall("toolu_1", AssistantTools.TopicTool, JsonDocument.Parse(input).RootElement),
                CancellationToken.None, scope);

        private AssistantActions Actions() => new(host.Context, tools, null!, null!, null!, clock, NullLogger<AssistantActions>.Instance);

        [Fact]
        public async Task A_topic_is_proposed_in_the_drawer_confirmed_on_its_card_and_undone()
        {
            Assert.Contains("set up market briefings", (await Run(Chips)).Json);
            host.Context.BriefingSettings.Add(BriefingPages.Defaults(Person));
            await host.Context.SaveChangesAsync();

            // A search naming a stock they hold is never made; with nothing else to read, there's no topic
            var named = await Run("""{ "title": "Acme and tariffs", "question": "What is said about tariffs?", "sources": ["web"], "search_terms": ["Acme Tools tariffs"] }""");
            Assert.True(named.IsError);
            Assert.Contains("Nothing was left for the topic to read", named.Json);

            var r = await Run(Chips);
            Assert.False(r.IsError, r.Json);
            Assert.Empty(host.Context.BriefingTopics);
            var action = await host.Context.AssistantActions.SingleAsync();
            Assert.Equal((AssistantActionKind.Topic, "Follow a topic: AI chips and export rules"), (action.Kind, action.Summary));

            var done = await Actions().ConfirmAsync(Person, action.AssistantActionId, null);
            Assert.Equal("done", done.Outcome);
            Assert.Contains("Its first update comes in your digest on Thursday, Jan 14.", done.Message);
            var topic = await host.Context.BriefingTopics.AsNoTracking().SingleAsync();
            Assert.Equal((TopicStates.On, "CDRW", 4, "filings,web"), (topic.State, topic.Follows, topic.Day, topic.Sources));
            Assert.Equal(new DateTimeOffset(2027, 1, 14, 12, 30, 0, TimeSpan.Zero), topic.NextRunAt);
            Assert.Contains("already has a topic called", (await Run(Chips)).Json);

            Assert.Equal("undone", (await Actions().UndoAsync(Person, action.AssistantActionId)).Outcome);
            Assert.Empty(host.Context.BriefingTopics);
        }

        [Fact]
        public async Task The_planner_cant_propose_a_topic()
        {
            host.Context.BriefingSettings.Add(BriefingPages.Defaults(Person));
            await host.Context.SaveChangesAsync();

            Assert.True((await Run(Chips, new PlannerScope(Guid.NewGuid(), []))).IsError);
            Assert.Empty(host.Context.AssistantActions);
        }
    }
}
