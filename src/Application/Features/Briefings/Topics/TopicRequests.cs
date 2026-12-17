using Elysian.Application.Exceptions;
using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Investments;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Assistant;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using static Elysian.Application.Features.Briefings.BriefingText;

namespace Elysian.Application.Features.Briefings
{
    // The Briefings page's Topics panel (robsmitha.com docs/market-briefings-review.md, Part 3, Phase 5). A topic starts as
    // a draft: read from the person's words by the assistant, or a ready-made one. It runs only once they start it, and
    // they can narrow it, pause it, preview it, run it now or delete it. A person sees and changes only their own.

    /// <summary>The Topics panel: the person's topics, the ready-made ones, and what they can do</summary>
    public record BriefingTopicsModel
    {
        public List<TopicModel> Topics { get; init; } = [];
        public List<ReadyTopicModel> ReadyMade { get; init; } = [];

        /// <summary>The assistant can read a topic in the person's own words; when it can't, <see cref="CantRead"/> says why</summary>
        public bool CanRead { get; init; }
        public string? CantRead { get; init; }

        /// <summary>The site searches the web at all</summary>
        public bool WebSearch { get; init; }

        /// <summary>What topics cost this month, New York time: part of the monthly limit the digest's writing uses</summary>
        public decimal MonthCost { get; init; }
        public int MostTopics { get; init; } = BriefingTopic.MostPerPerson;
        public int MostWords { get; init; } = BriefingTopic.MostWords;

        /// <summary>Briefings are on: a topic that's started runs</summary>
        public bool BriefingsOn { get; init; }

        /// <summary>The address is confirmed: a topic with its own email can be emailed</summary>
        public bool CanEmail { get; init; }
    }

    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetBriefingTopicsQuery : IRequest<BriefingTopicsModel>;

    public class GetBriefingTopicsQueryHandler(TopicPages pages) : IRequestHandler<GetBriefingTopicsQuery, BriefingTopicsModel>
    {
        public Task<BriefingTopicsModel> Handle(GetBriefingTopicsQuery request, CancellationToken cancellationToken) => pages.ListAsync(cancellationToken);
    }

    // ---- Reading a topic in the person's words

    /// <summary>The assistant reads the person's words into a draft topic, checked; nothing runs until they start it</summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record ReadBriefingTopicCommand(string Words) : IRequest<TopicModel>
    {
        /// <summary>The words stay out of logs</summary>
        public override string ToString() => nameof(ReadBriefingTopicCommand);
    }

    public class ReadBriefingTopicCommandValidator : AbstractValidator<ReadBriefingTopicCommand>
    {
        public ReadBriefingTopicCommandValidator()
        {
            RuleFor(c => c.Words).Must(w => !string.IsNullOrWhiteSpace(w)).WithMessage("Say what the topic is about.")
                .Must(w => w == null || w.Trim().Length <= BriefingTopic.MostWords).WithMessage($"Keep it to {BriefingTopic.MostWords} characters.");
        }
    }

    public class ReadBriefingTopicCommandHandler(ElysianContext context, TopicPages pages, TimeProvider clock, TopicReader? reader = null)
        : IRequestHandler<ReadBriefingTopicCommand, TopicModel>
    {
        /// <summary>Readings a person can ask for in a day: each is a model call</summary>
        public const int MostADay = 20;

        public async Task<TopicModel> Handle(ReadBriefingTopicCommand request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            if (reader == null) throw new ConflictException(TopicReader.Problems.Off);
            var userId = pages.UserId;
            var now = clock.GetUtcNow();
            await pages.RequireRoomAsync(cancellationToken);
            var dayStart = BriefingSchedule.At(MarketTime.NewYorkDate(now), TimeOnly.MinValue);
            if (await context.BriefingUsage.CountAsync(u => u.UserId == userId && u.Kind == TopicReader.UsageKind && u.CreatedAt >= dayStart, cancellationToken) >= MostADay)
            {
                throw new TooManyRequestsException("That's the most topics the assistant can read for you today. You can add a ready-made topic instead.",
                    BriefingSchedule.At(MarketTime.NewYorkDate(now).AddDays(1), TimeOnly.MinValue));
            }

            var words = TopicReadingCheck.Plain(request.Words, BriefingTopic.MostWords);
            var person = await pages.PersonAsync(cancellationToken);
            var stocks = await pages.StocksAsync(industries: true, cancellationToken);
            var (reading, problem, usage) = await reader.ReadAsync(words, stocks, person, cancellationToken);
            if (reading == null)
            {
                // What the call cost is kept, though nothing came of it
                await context.SaveChangesAsync(CancellationToken.None);
                throw new ConflictException(problem ?? TopicReader.Problems.Failed);
            }

            var (terms, members) = await WebPrivateNames.LoadAsync(context, userId, cancellationToken);
            var result = TopicReadingCheck.Check(reading with { OwnEmail = false }, words, stocks, terms, members);
            var topic = new BriefingTopic { UserId = userId, Words = words, State = TopicStates.Draft, CreatedAt = now, UpdatedAt = now };
            result.Reading.ApplyTo(topic);
            context.BriefingTopics.Add(topic);
            await pages.DropOldDraftsAsync(cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
            if (usage != null)
            {
                usage.TopicId = topic.BriefingTopicId;
                await context.SaveChangesAsync(cancellationToken);
            }
            return await pages.ModelAsync(topic, stocks, result.LeftOut, cancellationToken);
        }
    }

    // ---- A ready-made topic: no reading call, so it costs nothing to add

    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record AddReadyBriefingTopicCommand(string Key) : IRequest<TopicModel>;

    public class AddReadyBriefingTopicCommandHandler(ElysianContext context, TopicPages pages, TimeProvider clock)
        : IRequestHandler<AddReadyBriefingTopicCommand, TopicModel>
    {
        public async Task<TopicModel> Handle(AddReadyBriefingTopicCommand request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var template = TopicTemplates.Find(request.Key) ?? throw new NotFoundException("That isn't one of the ready-made topics.");
            var userId = pages.UserId;
            if (await context.BriefingTopics.AnyAsync(t => t.UserId == userId && t.ReadyMade == template.Key, cancellationToken))
            {
                throw new ConflictException("You have this topic already.");
            }
            await pages.RequireRoomAsync(cancellationToken);
            var now = clock.GetUtcNow();
            var stocks = await pages.StocksAsync(industries: template.FollowsIndustries.Length > 0, cancellationToken);
            var (reading, left) = Reading(template, stocks);
            var (terms, members) = await WebPrivateNames.LoadAsync(context, userId, cancellationToken);
            var result = TopicReadingCheck.Check(reading, "", stocks, terms, members);
            var topic = new BriefingTopic { UserId = userId, ReadyMade = template.Key, State = TopicStates.Draft, CreatedAt = now, UpdatedAt = now };
            result.Reading.ApplyTo(topic);
            context.BriefingTopics.Add(topic);
            await pages.DropOldDraftsAsync(cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
            return await pages.ModelAsync(topic, stocks, [.. left, .. result.LeftOut], cancellationToken);
        }

        /// <summary>The template as a reading: its industries become the stocks held or watched in them, as of now</summary>
        public static (TopicReading Reading, List<string> LeftOut) Reading(TopicTemplate template, IReadOnlyList<TopicStock> stocks)
        {
            var follows = template.Follows.ToList();
            var left = new List<string>();
            var why = template.Follows.Contains("@held") ? "Every stock you hold." : template.Follows.Contains("@all") ? "Every stock you hold or watch." : "";
            if (template.FollowsIndustries.Length > 0)
            {
                var inIndustry = stocks.Where(s => s.IsStock && s.Industry is string industry
                        && template.FollowsIndustries.Any(i => industry.Contains(i, StringComparison.OrdinalIgnoreCase)))
                    .Select(s => s.Symbol).Take(TopicReadingCheck.MostFollows).ToList();
                follows.AddRange(inIndustry);
                var named = template.FollowsIndustries[0];
                if (inIndustry.Count > 0)
                {
                    why = inIndustry.Count == 1 ? $"The one stock you hold or watch in {named}." : $"The {inIndustry.Count} stocks you hold or watch in {named}.";
                }
                else if (template.Sources.Contains(TopicSources.Filings) || template.Sources.Contains(TopicSources.Headlines))
                {
                    left.Add($"You hold or watch no stocks in {named}, so it reads no company's filings or headlines.");
                }
            }
            return (new TopicReading
            {
                Title = template.Title,
                Question = template.Question,
                Follows = follows,
                Why = why,
                Sources = [.. template.Sources],
                Facts = [.. template.Facts],
                FilingTerms = [.. template.FilingTerms],
                SearchTerms = [.. template.SearchTerms],
                ImportantIf = [.. template.ImportantIf],
                Every = template.Every,
                Day = template.Day,
            }, left);
        }
    }

    // ---- Changing a topic: only narrowing what it reads, and when and how it comes

    /// <summary>
    /// Narrows a topic: each list, when given, keeps only what the topic already has. A field not given is left as it is.
    /// To add to a topic, read it again in the person's own words.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record SaveBriefingTopicCommand(int Id, string? Title = null, List<string>? Follows = null, List<string>? Sources = null,
        List<string>? Facts = null, List<string>? FilingTerms = null, List<string>? SearchTerms = null, string? Every = null, string? Day = null,
        bool? OwnEmail = null) : IRequest<TopicModel>
    {
        public override string ToString() => nameof(SaveBriefingTopicCommand);
    }

    public class SaveBriefingTopicCommandValidator : AbstractValidator<SaveBriefingTopicCommand>
    {
        public SaveBriefingTopicCommandValidator()
        {
            RuleFor(c => c.Title).Must(t => t == null || TopicReadingCheck.Plain(t, 80).Length > 0).WithMessage("Give the topic a title.");
            RuleFor(c => c.Every).Must(e => e == null || TopicEvery.All.Contains(e)).WithMessage("A topic comes every week or every month.");
            RuleFor(c => c.Day).Must(d => d == null || TopicSchedule.Days.Contains(d)).WithMessage("Pick a weekday.");
            RuleFor(c => c).Must(c => new[] { c.Follows, c.Sources, c.Facts, c.FilingTerms, c.SearchTerms }.All(l => l == null || l.Count <= 20))
                .WithMessage("That's too many.");
        }
    }

    public class SaveBriefingTopicCommandHandler(ElysianContext context, TopicPages pages, TimeProvider clock)
        : IRequestHandler<SaveBriefingTopicCommand, TopicModel>
    {
        public const string OnlyNarrow = "Here a topic's stocks, sources and searches can only be taken away. To add to it, describe the topic again in your own words.";

        public async Task<TopicModel> Handle(SaveBriefingTopicCommand request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var topic = await pages.FindAsync(request.Id, cancellationToken);
            var now = clock.GetUtcNow();
            var reading = TopicReading.Of(topic);
            static List<string> Narrow(List<string>? given, List<string> current)
            {
                if (given == null) return current;
                var kept = given.Select(g => (g ?? "").Trim()).Where(g => g.Length > 0).Distinct().ToList();
                if (kept.Any(k => !current.Contains(k))) throw new ConflictException(OnlyNarrow);
                return [.. current.Where(kept.Contains)];
            }
            var sources = Narrow(request.Sources, reading.Sources);
            var narrowed = reading with
            {
                Title = request.Title != null ? TopicReadingCheck.Plain(request.Title, 80) : reading.Title,
                Follows = Narrow(request.Follows, reading.Follows),
                Sources = sources,
                // Saved data taken away takes its facts with it, so the check doesn't put it back
                Facts = sources.Contains(TopicSources.Saved) ? Narrow(request.Facts, reading.Facts) : [],
                FilingTerms = Narrow(request.FilingTerms, reading.FilingTerms),
                SearchTerms = Narrow(request.SearchTerms, reading.SearchTerms),
                Every = request.Every ?? reading.Every,
                Day = request.Day ?? reading.Day,
                OwnEmail = request.OwnEmail ?? reading.OwnEmail,
            };
            var stocks = await pages.StocksAsync(industries: false, cancellationToken);
            var (terms, members) = await WebPrivateNames.LoadAsync(context, topic.UserId, cancellationToken);
            // Checked again: a stock no longer held stays only if the person's words name it, a search only if it still passes
            var result = TopicReadingCheck.Check(narrowed, topic.Words, KeepFollowed(stocks, narrowed.Follows), terms, members);
            if (result.Reading.Sources.Count == 0) throw new ConflictException("A topic has to read something. Keep at least one of its sources.");
            result.Reading.ApplyTo(topic);
            topic.UpdatedAt = now;
            if (topic.State == TopicStates.On)
            {
                var person = await pages.PersonAsync(cancellationToken);
                topic.NextRunAt = TopicSchedule.Next(topic.Every, topic.Day, person.SendAt, now, topic.ReadyMade);
            }
            await context.SaveChangesAsync(cancellationToken);
            return await pages.ModelAsync(topic, stocks, result.LeftOut, cancellationToken);
        }

        /// <summary>A stock the topic already follows stays checkable when narrowing, though it's no longer on the list</summary>
        private static List<TopicStock> KeepFollowed(List<TopicStock> stocks, List<string> follows) =>
            [.. stocks, .. follows.Where(f => f is not ("@held" or "@all") && !stocks.Any(s => s.Symbol == f)).Select(f => new TopicStock(f, f, false, true, null))];
    }

    // ---- Starting, pausing and deleting

    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record StartBriefingTopicCommand(int Id) : IRequest<TopicModel>;

    public class StartBriefingTopicCommandHandler(ElysianContext context, TopicPages pages, TimeProvider clock)
        : IRequestHandler<StartBriefingTopicCommand, TopicModel>
    {
        public async Task<TopicModel> Handle(StartBriefingTopicCommand request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var topic = await pages.FindAsync(request.Id, cancellationToken);
            if (topic.State != TopicStates.Draft) return await pages.ModelAsync(topic, null, [], cancellationToken);
            var started = await context.BriefingTopics.CountAsync(t => t.UserId == topic.UserId && t.State != TopicStates.Draft, cancellationToken);
            if (started >= BriefingTopic.MostPerPerson)
            {
                throw new ConflictException($"You can have {BriefingTopic.MostPerPerson} topics. Delete one to start this one.");
            }
            if (TopicLists.Csv(topic.Sources).Count == 0) throw new ConflictException("This topic doesn't read anything yet.");
            var now = clock.GetUtcNow();
            var person = await pages.PersonAsync(cancellationToken);
            topic.State = TopicStates.On;
            topic.PausedReason = null;
            topic.EmptyRuns = 0;
            topic.NextRunAt = TopicSchedule.Next(topic.Every, topic.Day, person.SendAt, now, topic.ReadyMade);
            topic.UpdatedAt = now;
            await context.SaveChangesAsync(cancellationToken);
            return await pages.ModelAsync(topic, null, [], cancellationToken);
        }
    }

    /// <summary>Pauses a topic, or starts it again; a paused topic doesn't run, and keeps its story and what it has seen</summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record PauseBriefingTopicCommand(int Id, bool Paused) : IRequest<TopicModel>;

    public class PauseBriefingTopicCommandHandler(ElysianContext context, TopicPages pages, TimeProvider clock)
        : IRequestHandler<PauseBriefingTopicCommand, TopicModel>
    {
        public async Task<TopicModel> Handle(PauseBriefingTopicCommand request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var topic = await pages.FindAsync(request.Id, cancellationToken);
            if (topic.State == TopicStates.Draft) throw new ConflictException("Start this topic first.");
            var now = clock.GetUtcNow();
            if (request.Paused && topic.State == TopicStates.On)
            {
                topic.State = TopicStates.Paused;
                topic.PausedReason = TopicPauses.You;
                topic.NextRunAt = null;
                topic.UpdatedAt = now;
            }
            else if (!request.Paused && topic.State == TopicStates.Paused)
            {
                var person = await pages.PersonAsync(cancellationToken);
                topic.State = TopicStates.On;
                topic.PausedReason = null;
                topic.EmptyRuns = 0;
                topic.NextRunAt = TopicSchedule.Next(topic.Every, topic.Day, person.SendAt, now, topic.ReadyMade);
                topic.UpdatedAt = now;
            }
            await context.SaveChangesAsync(cancellationToken);
            return await pages.ModelAsync(topic, null, [], cancellationToken);
        }
    }

    /// <summary>Deletes a topic. Its past updates stay in the list of past briefings until they're forgotten with the rest.</summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record DeleteBriefingTopicCommand(int Id) : IRequest<BriefingTopicsModel>;

    public class DeleteBriefingTopicCommandHandler(ElysianContext context, TopicPages pages) : IRequestHandler<DeleteBriefingTopicCommand, BriefingTopicsModel>
    {
        public async Task<BriefingTopicsModel> Handle(DeleteBriefingTopicCommand request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var topic = await pages.FindAsync(request.Id, cancellationToken);
            context.BriefingTopics.Remove(topic);
            await context.SaveChangesAsync(cancellationToken);
            return await pages.ListAsync(cancellationToken);
        }
    }

    // ---- Preview, and Run now

    /// <summary>
    /// Runs a topic now, as the person, for the page: a preview shows what a run would find and keeps nothing (a draft can
    /// be previewed); Run now is a real run that counts, shown on the page and never emailed. Within the person's monthly
    /// limit; its web searches and writing stop inside <see cref="MostTime"/>.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record RunBriefingTopicCommand(int Id, bool Preview) : IRequest<PastBriefingModel>;

    public class RunBriefingTopicCommandHandler(ElysianContext context, TopicPages pages, ISender sender, TimeProvider clock, TopicRunner runner)
        : IRequestHandler<RunBriefingTopicCommand, PastBriefingModel>
    {
        /// <summary>Previews and runs from the page a person can make in a day</summary>
        public const int MostADay = 10;

        /// <summary>Below the 95 seconds the site's Worker gives RunBriefingTopic, so the page hears why</summary>
        public static readonly TimeSpan MostTime = TimeSpan.FromSeconds(80);

        public static readonly TimeSpan WritingMargin = TimeSpan.FromSeconds(10);

        public const string TookTooLong = "The topic took too long to run. Try again in a few minutes.";

        public async Task<PastBriefingModel> Handle(RunBriefingTopicCommand request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var topic = await pages.FindAsync(request.Id, cancellationToken);
            if (!request.Preview && topic.State == TopicStates.Draft) throw new ConflictException("Start this topic first, or preview it.");
            var now = clock.GetUtcNow();
            var today = MarketTime.NewYorkDate(now);
            var dayStart = BriefingSchedule.At(today, TimeOnly.MinValue);
            var runs = await context.Briefings.CountAsync(b => b.UserId == topic.UserId && b.CreatedAt >= dayStart
                && (b.Kind == BriefingKinds.TopicPreview || (b.Kind == BriefingKinds.Topic && b.Period.Contains("T"))), cancellationToken);
            if (runs >= MostADay)
            {
                throw new TooManyRequestsException("That's the most topic runs from the page for today. Your topics still run on their days.",
                    BriefingSchedule.At(today.AddDays(1), TimeOnly.MinValue));
            }

            var period = request.Preview
                ? $"{topic.BriefingTopicId}:{now.UtcDateTime:yyyy-MM-ddTHH:mm:ss}"
                : $"{topic.BriefingTopicId}:{MarketTime.ToNewYork(now):yyyy-MM-ddTHH:mm}";
            var kind = request.Preview ? BriefingKinds.TopicPreview : BriefingKinds.Topic;
            if (await context.Briefings.AnyAsync(b => b.UserId == topic.UserId && b.Kind == kind && b.Period == period, cancellationToken))
            {
                throw new ConflictException("This topic ran a moment ago. Try again in a minute.");
            }
            var row = new Briefing
            {
                PublicId = BriefingTokens.NewPublicId(),
                UserId = topic.UserId,
                Kind = kind,
                Period = period,
                State = BriefingStates.Building,
                Attempts = 1,
                AttemptedAt = now,
                CreatedAt = now,
                DueAt = now,
                SendBy = now,
                CoversFrom = topic.LastRunAt ?? now.AddDays(topic.Every == TopicEvery.Month ? -31 : -7),
                CoversTo = now,
            };
            var person = await pages.PersonAsync(cancellationToken);
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                limit.CancelAfter(MostTime);
                try
                {
                    await runner.RunAsync(row, topic, person, null, new SenderAsk(sender), today, now, clock.GetUtcNow() + MostTime - WritingMargin, limit.Token);
                }
                catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    // What the searches and writing cost is kept, though the run isn't
                    var tracked = context.Entry(topic);
                    if (tracked.State == EntityState.Modified)
                    {
                        tracked.CurrentValues.SetValues(tracked.OriginalValues);
                        tracked.State = EntityState.Unchanged;
                    }
                    if (context.ChangeTracker.Entries<BriefingUsage>().Any(e => e.State == EntityState.Added)) await context.SaveChangesAsync(CancellationToken.None);
                    throw new ConflictException(TookTooLong);
                }
            }
            if (row.State == BriefingStates.Ready) row.State = BriefingStates.OnPage;
            row.ToEmail = false;
            row.DeliveredAt = now;
            context.Briefings.Add(row);
            await context.SaveChangesAsync(cancellationToken);
            return BriefingPages.Past(row);
        }
    }

    // ---- Shared

    /// <summary>What the Topics panel shows, and the signed-in person's own topics</summary>
    public class TopicPages(ElysianContext context, IClaimsPrincipalAccessor principal, BriefingPages briefings, ISender sender, IMarketData market,
        ITenantSettings<BriefingsSettings> settings, BriefingBuilder builder, TimeProvider clock, TopicReader? reader = null, IWebSearch? web = null)
    {
        /// <summary>A topic's runs listed on the panel</summary>
        public const int RunsShown = 5;

        /// <summary>Marks of Not useful, among a topic's last five, before a pause is suggested</summary>
        public const int NotUsefulMarks = 3;

        public string UserId => principal.UserId!;

        public void RequireAvailable() => briefings.RequireAvailable();

        public async Task<BriefingTopic> FindAsync(int id, CancellationToken cancellationToken) =>
            await context.BriefingTopics.FirstOrDefaultAsync(t => t.BriefingTopicId == id && t.UserId == UserId, cancellationToken)
                ?? throw new NotFoundException("That topic isn't there any more.");

        /// <summary>The person's settings, or the defaults when they have none yet</summary>
        public async Task<BriefingSettings> PersonAsync(CancellationToken cancellationToken) =>
            await context.BriefingSettings.AsNoTracking().FirstOrDefaultAsync(s => s.UserId == UserId, cancellationToken) ?? BriefingPages.Defaults(UserId);

        /// <summary>What they hold and watch, as the person: names, and industries when asked for; never amounts</summary>
        public Task<List<TopicStock>> StocksAsync(bool industries, CancellationToken cancellationToken) =>
            TopicPortfolio.LoadAsync(new SenderAsk(sender), industries ? market : null, cancellationToken);

        /// <summary>Room for one more: the most topics, drafts aside</summary>
        public async Task RequireRoomAsync(CancellationToken cancellationToken)
        {
            if (await context.BriefingTopics.CountAsync(t => t.UserId == UserId && t.State != TopicStates.Draft, cancellationToken) >= BriefingTopic.MostPerPerson)
            {
                throw new ConflictException($"You have {BriefingTopic.MostPerPerson} topics, the most. Delete one to add another.");
            }
        }

        /// <summary>A person keeps their last few drafts; an older one goes when a new one comes</summary>
        public async Task DropOldDraftsAsync(CancellationToken cancellationToken)
        {
            var drafts = await context.BriefingTopics.Where(t => t.UserId == UserId && t.State == TopicStates.Draft)
                .OrderByDescending(t => t.CreatedAt).ToListAsync(cancellationToken);
            var adding = context.ChangeTracker.Entries<BriefingTopic>().Count(e => e.State == EntityState.Added);
            context.BriefingTopics.RemoveRange(drafts.Skip(Math.Max(0, BriefingTopic.MostDrafts - adding)));
        }

        public async Task<BriefingTopicsModel> ListAsync(CancellationToken cancellationToken)
        {
            briefings.RequireAvailable();
            var now = clock.GetUtcNow();
            var topics = await context.BriefingTopics.AsNoTracking().Where(t => t.UserId == UserId)
                .OrderBy(t => t.State == TopicStates.Draft ? 1 : 0).ThenBy(t => t.CreatedAt).ToListAsync(cancellationToken);
            var stocks = topics.Count == 0 ? [] : await StocksAsync(industries: false, cancellationToken);
            var person = await PersonAsync(cancellationToken);
            var runs = await RunsAsync(cancellationToken);
            var costs = await CostsAsync(now, cancellationToken);
            var models = new List<TopicModel>();
            foreach (var topic in topics)
            {
                models.Add(await ModelAsync(topic, stocks, [], cancellationToken, runs, costs));
            }
            var host = settings.Value;
            var spend = await BriefingWriter.SpendAsync(context, UserId, now, cancellationToken);
            var cantRead = reader == null || !host.Writing || !person.AiWriting ? TopicReader.Problems.Off
                : spend.Person + TopicReader.ReservePerCall > person.MonthlyLimit ? TopicReader.Problems.Limit
                : spend.Site + TopicReader.ReservePerCall > host.TenantMonthlyDollars ? TopicReader.Problems.SiteLimit
                : null;
            var user = await briefings.UserAsync(cancellationToken);
            var confirmed = person.ConfirmedEmail != null && person.ConfirmedEmail == BriefingBuilder.Normalize(user.Email);
            return new BriefingTopicsModel
            {
                Topics = models,
                ReadyMade = [.. TopicTemplates.All.Select(t => new ReadyTopicModel(t.Key, t.Title, t.What, TopicSchedule.Words(t.Every, t.Day), t.Web,
                    topics.Any(x => x.ReadyMade == t.Key)))],
                CanRead = cantRead == null,
                CantRead = cantRead,
                WebSearch = web?.On == true,
                MonthCost = decimal.Round(costs.Values.Sum(), 2, MidpointRounding.AwayFromZero),
                BriefingsOn = person.On && person.PausedReason == null,
                CanEmail = confirmed && builder.Sender != null,
            };
        }

        /// <summary>The person's topic runs, newest first, by topic</summary>
        private async Task<Dictionary<int, List<Briefing>>> RunsAsync(CancellationToken cancellationToken)
        {
            var rows = await context.Briefings.AsNoTracking().Where(b => b.UserId == UserId && b.Kind == BriefingKinds.Topic)
                .OrderByDescending(b => b.DueAt).Take(300).ToListAsync(cancellationToken);
            return rows.GroupBy(b => TopicIdOf(b.Period)).Where(g => g.Key != null).ToDictionary(g => g.Key!.Value, g => g.ToList());
        }

        /// <summary>What each topic cost this month: its reading, runs, previews and searches</summary>
        private async Task<Dictionary<int, decimal>> CostsAsync(DateTimeOffset now, CancellationToken cancellationToken)
        {
            var from = BriefingWriter.MonthStart(now);
            var rows = await context.BriefingUsage.AsNoTracking().Where(u => u.UserId == UserId && u.TopicId != null && u.CreatedAt >= from)
                .Select(u => new { u.TopicId, u.Cost }).ToListAsync(cancellationToken);
            return rows.GroupBy(r => r.TopicId!.Value).ToDictionary(g => g.Key, g => g.Sum(r => r.Cost));
        }

        /// <summary>"12:2027-01-15" or "12:2027-01-15T09:30" is topic 12</summary>
        public static int? TopicIdOf(string period) =>
            int.TryParse(period.Split(':')[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) ? id : null;

        public async Task<TopicModel> ModelAsync(BriefingTopic topic, List<TopicStock>? stocks, List<string> leftOut, CancellationToken cancellationToken,
            Dictionary<int, List<Briefing>>? runs = null, Dictionary<int, decimal>? costs = null)
        {
            stocks ??= await StocksAsync(industries: false, cancellationToken);
            runs ??= await RunsAsync(cancellationToken);
            costs ??= await CostsAsync(clock.GetUtcNow(), cancellationToken);
            var reading = TopicReading.Of(topic);
            var mine = runs.GetValueOrDefault(topic.BriefingTopicId) ?? [];
            var ids = mine.Select(r => r.BriefingId).ToList();
            var marks = ids.Count == 0 ? [] : await context.BriefingFeedback.AsNoTracking().Where(f => f.UserId == topic.UserId && ids.Contains(f.BriefingId))
                .OrderByDescending(f => f.UpdatedAt).Take(5).Select(f => f.Useful).ToListAsync(cancellationToken);
            var today = MarketTime.NewYorkDate(clock.GetUtcNow());
            var last = mine.FirstOrDefault(r => r.State is not (BriefingStates.Building or BriefingStates.Failed));
            string? suggestion = null;
            if (topic.State == TopicStates.On && topic.EmptyRuns >= TopicRunner.SuggestPauseAfter)
            {
                suggestion = $"{topic.EmptyRuns} runs in a row found nothing new. You could pause it.";
            }
            else if (topic.State == TopicStates.On && marks.Count(m => !m) >= NotUsefulMarks)
            {
                suggestion = $"You marked {marks.Count(m => !m)} of its last {marks.Count} items Not useful. You could pause it, or take away what you don't need.";
            }
            return new TopicModel
            {
                Id = topic.BriefingTopicId,
                State = topic.State,
                PausedReason = topic.PausedReason,
                Words = topic.Words,
                ReadyMade = topic.ReadyMade,
                Reading = reading,
                Plain = TopicWords.Plain(reading, stocks),
                LeftOut = leftOut,
                Stocks = [.. reading.Follows.Where(f => f is not ("@held" or "@all"))
                    .Select(f => stocks.FirstOrDefault(s => s.Symbol == f) is { } s ? new TopicStockModel(s.Symbol, s.Name, s.Owned) : new TopicStockModel(f, f, false))],
                LastRunAt = topic.LastRunAt,
                LastRun = last == null ? null : $"{Short(MarketTime.NewYorkDate(last.DueAt), today)}: {(last.State == BriefingStates.Skipped || last.ItemCount == 0 ? "nothing new" : $"{last.ItemCount} new")}",
                LastRunId = last?.Content != null ? last.PublicId : null,
                NextRunAt = topic.State == TopicStates.On ? topic.NextRunAt : null,
                MonthCost = decimal.Round(costs.GetValueOrDefault(topic.BriefingTopicId), 2, MidpointRounding.AwayFromZero),
                EmptyRuns = topic.EmptyRuns,
                Suggestion = suggestion,
                Stale = [.. reading.Follows.Where(f => f is not ("@held" or "@all") && !stocks.Any(s => s.Symbol == f))],
                Runs = [.. mine.Take(RunsShown).Select(BriefingPages.Past)],
            };
        }
    }
}
