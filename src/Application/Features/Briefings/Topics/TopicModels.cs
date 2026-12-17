using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Investments.Models;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Assistant;
using static Elysian.Application.Features.Briefings.BriefingText;

namespace Elysian.Application.Features.Briefings
{
    /// <summary>
    /// A topic's reading (robsmitha.com docs/market-briefings-review.md, Part 3 §1): what it follows, reads and searches,
    /// and when it runs. It comes from the reading model, a ready-made topic, the drawer's proposal or the page's chips,
    /// and is always checked by <see cref="TopicReadingCheck"/> before it's kept.
    /// </summary>
    public record TopicReading
    {
        public string Title { get; init; } = "";
        public string Question { get; init; } = "";

        /// <summary>Symbols, or "@held" (every stock held) or "@all" (held and watched), worked out at each run</summary>
        public List<string> Follows { get; init; } = [];
        public string Why { get; init; } = "";
        public List<string> Sources { get; init; } = [];

        /// <summary><see cref="TopicFacts.All"/>: saved figures and events</summary>
        public List<string> Facts { get; init; } = [];
        public List<string> FilingTerms { get; init; } = [];
        public List<string> SearchTerms { get; init; } = [];
        public List<string> ImportantIf { get; init; } = [];
        public List<string> Ignore { get; init; } = [];
        public string Every { get; init; } = TopicEvery.Week;

        /// <summary>"mon" to "fri"</summary>
        public string Day { get; init; } = "fri";
        public bool OwnEmail { get; init; }

        public static TopicReading Of(BriefingTopic topic) => new()
        {
            Title = topic.Title,
            Question = topic.Question,
            Follows = TopicLists.Csv(topic.Follows),
            Why = topic.Why,
            Sources = TopicLists.Csv(topic.Sources),
            Facts = TopicLists.Csv(topic.Facts),
            FilingTerms = TopicLists.Read(topic.FilingTerms),
            SearchTerms = TopicLists.Read(topic.SearchTerms),
            ImportantIf = TopicLists.Read(topic.ImportantIf),
            Ignore = TopicLists.Read(topic.Ignore),
            Every = topic.Every,
            Day = TopicSchedule.DayKey(topic.Day),
            OwnEmail = topic.OwnEmail,
        };

        /// <summary>Writes the reading onto the topic; the caller has checked it</summary>
        public void ApplyTo(BriefingTopic topic)
        {
            topic.Title = Title;
            topic.Question = Question;
            topic.Follows = string.Join(',', Follows);
            topic.Why = Why;
            topic.Sources = string.Join(',', Sources);
            topic.Facts = string.Join(',', Facts);
            topic.FilingTerms = TopicLists.Write(FilingTerms);
            topic.SearchTerms = TopicLists.Write(SearchTerms);
            topic.ImportantIf = TopicLists.Write(ImportantIf);
            topic.Ignore = TopicLists.Write(Ignore);
            topic.Every = Every;
            topic.Day = TopicSchedule.DayNumber(Day);
            topic.OwnEmail = OwnEmail;
        }
    }

    /// <summary>What the settings page shows for one topic</summary>
    public record TopicModel
    {
        public int Id { get; init; }
        public string State { get; init; } = TopicStates.Draft;
        public string? PausedReason { get; init; }

        /// <summary>What the person typed; "" for a ready-made topic</summary>
        public string Words { get; init; } = "";
        public string? ReadyMade { get; init; }
        public TopicReading Reading { get; init; } = new();

        /// <summary>The reading in plain words, a line each: what it follows, reads, searches, and when</summary>
        public List<string> Plain { get; init; } = [];

        /// <summary>What code left out of the reading, and why, when it was read</summary>
        public List<string> LeftOut { get; init; } = [];

        /// <summary>The stocks it follows, with whether each is held: for the chips</summary>
        public List<TopicStockModel> Stocks { get; init; } = [];

        public DateTimeOffset? LastRunAt { get; init; }

        /// <summary>"Jan 15: 2 new", "Jan 22: nothing new"</summary>
        public string? LastRun { get; init; }

        /// <summary>The last run's page, when it has one</summary>
        public string? LastRunId { get; init; }
        public DateTimeOffset? NextRunAt { get; init; }

        /// <summary>What it cost this month, New York time, its readings and previews included</summary>
        public decimal MonthCost { get; init; }
        public int EmptyRuns { get; init; }

        /// <summary>"4 runs in a row found nothing new. Pause it?"; null when there's nothing to suggest</summary>
        public string? Suggestion { get; init; }

        /// <summary>Stocks it follows that are no longer held or watched</summary>
        public List<string> Stale { get; init; } = [];

        /// <summary>Its last runs, newest first</summary>
        public List<PastBriefingModel> Runs { get; init; } = [];
    }

    public record TopicStockModel(string Symbol, string Name, bool Owned);

    /// <param name="What">What it reads, in a few words</param>
    /// <param name="Added">The person already has it</param>
    public record ReadyTopicModel(string Key, string Title, string What, string When, bool Web, bool Added);

    /// <summary>How an item of a topic's update relates to what the topic had seen</summary>
    public static class TopicMarks
    {
        public const string New = "new";
        public const string Changed = "changed";

        /// <summary>Still the same: an open thread that hasn't moved</summary>
        public const string Same = "same";

        public static string Word(string mark) => mark switch { New => "New", Changed => "Changed", _ => "Still the same" };
    }

    /// <summary>Where an item's facts came from</summary>
    public static class TopicItemKinds
    {
        public const string Fact = "fact";
        public const string Filing = "filing";
        public const string Headline = "headline";
        public const string Web = "web";
        public const string Thread = "thread";
    }

    /// <summary>
    /// One item of a topic's update. Every word of the text was checked against the facts or passage it came from; the
    /// quote, word for word, against the passage. The source, site, date and link are code's, never the model's.
    /// </summary>
    public record TopicItemModel
    {
        public int Number { get; init; }
        public string Mark { get; init; } = TopicMarks.New;
        public string Kind { get; init; } = TopicItemKinds.Fact;
        public string Text { get; init; } = "";

        /// <summary>Words copied from the passage, for a filing, headline or web page</summary>
        public string? Quote { get; init; }

        /// <summary>"10-Q, filed Jan 11. SEC EDGAR.", "trade.example.gov, Jan 13. Found by web search."</summary>
        public string Source { get; init; } = "";
        public string? Url { get; init; }
        public DateOnly Date { get; init; }
        public string? Symbol { get; init; }

        /// <summary>What it is, for the topic's own ledger: "web:https://…", "claims:2027-01-09"</summary>
        public string Key { get; init; } = "";
        public string Hash { get; init; } = "";
    }

    public record TopicThreadModel(DateOnly Date, string Text);

    /// <summary>A topic run's own parts, in its <see cref="BriefingContent"/>: the page and its email are made from them</summary>
    public record TopicRunContent
    {
        public int TopicId { get; init; }
        public string Title { get; init; } = "";
        public string Question { get; init; } = "";

        /// <summary>"Why this topic: …", from code</summary>
        public string Why { get; init; } = "";

        /// <summary>"Looked at: saved figures, filings for 2 companies and one web search (3 results, 2 used)."</summary>
        public string LookedAt { get; init; } = "";

        /// <summary>"Covers Jan 8 to Jan 15."</summary>
        public string Covers { get; init; } = "";

        /// <summary>New and changed first, then still the same</summary>
        public List<TopicItemModel> Items { get; init; } = [];

        /// <summary>The story so far, as of this run; null until a run writes one</summary>
        public string? Story { get; init; }
        public DateOnly? StorySince { get; init; }
        public List<TopicThreadModel> Threads { get; init; } = [];

        /// <summary>A preview: shown once, never emailed, and nothing it found was kept</summary>
        public bool Preview { get; init; }

        /// <summary>On its schedule, for the digest: the next digest carries it</summary>
        public bool ForDigest { get; init; }

        /// <summary>It used the web: the email says web results aren't checked the way filings are</summary>
        public bool WebUsed { get; init; }

        /// <summary>Said once, when the topic was paused after this run or a pause is suggested</summary>
        public string? PauseLine { get; init; }

        public int NewCount => Items.Count(i => i.Mark is TopicMarks.New or TopicMarks.Changed);
    }

    /// <summary>Lists kept as JSON or comma-separated text on the topic's row</summary>
    public static class TopicLists
    {
        public static List<string> Read(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return [];
            try
            {
                return JsonSerializer.Deserialize<List<string>>(json) ?? [];
            }
            catch (JsonException)
            {
                return [];
            }
        }

        /// <summary>Kept as written ("Oil & Gas", not "Oil \u0026 Gas"), so it fits its column; never rendered from here</summary>
        public static readonly JsonSerializerOptions Compact = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        public static string Write(IEnumerable<string> items) => JsonSerializer.Serialize(items.ToList(), Compact);

        public static List<string> Csv(string? text) =>
            [.. (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

        public static Dictionary<string, string> Seen(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new(StringComparer.Ordinal);
            try
            {
                return new Dictionary<string, string>(JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [], StringComparer.Ordinal);
            }
            catch (JsonException)
            {
                return new(StringComparer.Ordinal);
            }
        }

        public static List<TopicThreadModel> Threads(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return [];
            try
            {
                return JsonSerializer.Deserialize<List<TopicThreadModel>>(json, BriefingBuilder.Json) ?? [];
            }
            catch (JsonException)
            {
                return [];
            }
        }
    }

    /// <summary>
    /// The saved figures and events a topic can read (Part 3 §2): the economy's lines the digest has, the weekly figures
    /// FRED gives (Phase 6's series), and the digest's sections about stocks.
    /// </summary>
    public static class TopicFacts
    {
        // The economy's lines, by their keys in BriefingEvents
        public const string Fed = "fed";
        public const string Cpi = "cpi";
        public const string Pce = "pce";
        public const string Jobs = "jobs";
        public const string Gdp = "gdp";

        // Weekly figures, written here
        public const string Treasury10 = "treasury10";
        public const string Treasury2 = "treasury2";
        public const string Claims = "claims";
        public const string Mortgage = "mortgage";
        public const string Oil = "oil";
        public const string Gasoline = "gasoline";

        public static readonly IReadOnlyList<string> Economy = [Fed, Cpi, Pce, Jobs, Gdp];
        public static readonly IReadOnlyList<string> Figures = [Treasury10, Treasury2, Claims, Mortgage, Oil, Gasoline];

        /// <summary>The digest's sections about stocks a topic may read</summary>
        public static readonly IReadOnlyList<string> Sections =
        [
            BriefingSections.Earnings, BriefingSections.Insiders, BriefingSections.InsiderSales, BriefingSections.Dividends,
            BriefingSections.Congress, BriefingSections.Lobbying, BriefingSections.Filings, BriefingSections.Moves,
        ];

        public static readonly IReadOnlyList<string> All = [.. Economy, .. Figures, .. Sections];

        public static string Words(string fact) => fact switch
        {
            Fed => "the Fed's decisions",
            Cpi => "CPI inflation",
            Pce => "PCE inflation",
            Jobs => "the jobs report",
            Gdp => "GDP",
            Treasury10 => "the 10-year Treasury yield",
            Treasury2 => "the 2-year Treasury yield",
            Claims => "weekly jobless claims",
            Mortgage => "30-year mortgage rates",
            Oil => "oil prices",
            Gasoline => "gasoline prices",
            BriefingSections.InsiderSales => "insider sales",
            BriefingSections.Lobbying => "lobbying votes",
            _ => BriefingSections.Words(fact),
        };

        /// <summary>The digest's sections a topic's facts need</summary>
        public static List<string> SectionsFor(IReadOnlyCollection<string> facts)
        {
            var sections = Sections.Where(facts.Contains).ToList();
            if (facts.Any(f => Economy.Contains(f) || Figures.Contains(f))) sections.Add(BriefingSections.Economy);
            return sections;
        }

        /// <summary>An economy line's set, from its key ("pce-soon:2027-01-29" is pce)</summary>
        public static string? EconomySetOf(string key)
        {
            var head = key.Split(':')[0];
            if (head.EndsWith("-soon", StringComparison.Ordinal)) head = head[..^5];
            return Economy.Contains(head) ? head : null;
        }

        /// <summary>The weekly figures a topic reads, each as a line code wrote, keyed by its own date</summary>
        public static List<EventLine> FigureLines(EconomyModel? economy, IReadOnlyCollection<string> facts, DateOnly today)
        {
            var lines = new List<EventLine>();
            if (economy == null) return lines;
            void Add(string key, decimal value, DateOnly date, string text, string source) =>
                lines.Add(new EventLine(BriefingTopics.Economy, null,
                    new BriefingLineModel($"{key}:{date:yyyy-MM-dd}", BriefingEvents.Hash(value), BriefingEventKinds.EconomyOut, date, text, null, source)));

            if (facts.Contains(Treasury10) && economy.Treasury10 is { } ten)
            {
                var year = ten.YearEarlier is decimal y ? $", against {Rate(y)} a year before" : "";
                Add(Treasury10, ten.Value, ten.Date, $"The 10-year Treasury yield was {Rate(ten.Value)} on {Short(ten.Date, today)}{year}.", "FRED (Federal Reserve Board).");
            }
            if (facts.Contains(Treasury2) && economy.Treasury2 is { } two)
            {
                Add(Treasury2, two.Value, two.Date, $"The 2-year Treasury yield was {Rate(two.Value)} on {Short(two.Date, today)}.", "FRED (Federal Reserve Board).");
            }
            if (facts.Contains(Claims) && economy.JoblessClaims is { } claims)
            {
                var before = claims.Previous is decimal p ? $", {UpDown(claims.Value, p)} from {Count(p)} the week before" : "";
                Add(Claims, claims.Value, claims.Date, $"Weekly jobless claims were {Count(claims.Value)} for the week ending {Short(claims.Date, today)}{before}.", "FRED (Department of Labor).");
            }
            if (facts.Contains(Mortgage) && economy.Mortgage30 is { } mortgage)
            {
                var before = mortgage.Previous is decimal p ? $", {UpDown(mortgage.Value, p)} from {Rate(p)} the week before" : "";
                Add(Mortgage, mortgage.Value, mortgage.Date, $"The average 30-year mortgage rate was {Rate(mortgage.Value)} on {Short(mortgage.Date, today)}{before}.", "FRED (Freddie Mac).");
            }
            if (facts.Contains(Oil) && economy.Oil is { } oil)
            {
                var before = oil.Previous is decimal p && oil.PreviousDate is DateOnly pd ? $", {UpDown(oil.Value, p)} from {Price(p)} on {Short(pd, today)}" : "";
                Add(Oil, oil.Value, oil.Date, $"West Texas crude oil was {Price(oil.Value)} a barrel on {Short(oil.Date, today)}{before}.", "FRED (Energy Information Administration).");
            }
            if (facts.Contains(Gasoline) && economy.Gasoline is { } gas)
            {
                var before = gas.Previous is decimal p ? $", {UpDown(gas.Value, p)} from {Price(p)} the week before" : "";
                Add(Gasoline, gas.Value, gas.Date, $"Regular gasoline averaged {Price(gas.Value)} a gallon in the week of {Short(gas.Date, today)}{before}.", "FRED (Energy Information Administration).");
            }
            return lines;
        }

        private static string Rate(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture) + "%";

        private static string UpDown(decimal now, decimal before) => now > before ? "up" : now < before ? "down" : "unchanged";
    }

    /// <summary>
    /// When a topic runs: on its weekday at the person's digest time (New York), every week or on the first of that
    /// weekday each month. It's built from an hour before, so an update for the digest is ready when the digest is built.
    /// </summary>
    public static class TopicSchedule
    {
        public static readonly TimeSpan BuildBefore = TimeSpan.FromMinutes(60);

        /// <summary>A topic email that can't go within this of its time goes into the next digest instead</summary>
        public static readonly TimeSpan SendWithin = TimeSpan.FromHours(6);

        /// <summary>The ready-made earnings topic runs in the months companies report</summary>
        public static readonly IReadOnlySet<int> EarningsMonths = new HashSet<int> { 1, 2, 4, 5, 7, 8, 10, 11 };

        private static readonly string[] Keys = ["sun", "mon", "tue", "wed", "thu", "fri", "sat"];

        public static readonly IReadOnlyList<string> Days = ["mon", "tue", "wed", "thu", "fri"];

        public static string DayKey(int day) => day is >= 1 and <= 5 ? Keys[day] : "fri";

        public static int DayNumber(string day) => Array.IndexOf(Keys, day) is var n and >= 1 and <= 5 ? n : (int)DayOfWeek.Friday;

        /// <summary>The next run after <paramref name="after"/>: its time, New York time turned into UTC</summary>
        public static DateTimeOffset Next(string every, int day, TimeOnly at, DateTimeOffset after, string? readyMade = null)
        {
            var date = Investments.MarketTime.NewYorkDate(after);
            for (var i = 0; i < 800; i++, date = date.AddDays(1))
            {
                if ((int)date.DayOfWeek != day) continue;
                if (every == TopicEvery.Month && date.Day > 7) continue;
                if (readyMade == TopicTemplates.EarningsSeason && !EarningsMonths.Contains(date.Month)) continue;
                var run = BriefingSchedule.At(date, at);
                if (run > after) return run;
            }
            return BriefingSchedule.At(date, at);
        }

        /// <summary>"Weekly on Friday", "Monthly, on the first Friday"</summary>
        public static string Words(string every, string day)
        {
            var name = CultureInfo.InvariantCulture.DateTimeFormat.GetDayName((DayOfWeek)DayNumber(day));
            return every == TopicEvery.Month ? $"Monthly, on the first {name}" : $"Weekly on {name}";
        }
    }

    /// <summary>A ready-made topic (Part 3 §2): no reading call, so adding one costs nothing</summary>
    /// <param name="FollowsIndustries">Follows the stocks held or watched in these industries, as of when it's added</param>
    public record TopicTemplate(string Key, string Title, string Question, string What, string[] Facts, string[] Sources, string[] Follows,
        string[] FollowsIndustries, string[] FilingTerms, string[] SearchTerms, string[] ImportantIf, string Every, string Day)
    {
        public bool Web => Sources.Contains(TopicSources.Web);
    }

    public static class TopicTemplates
    {
        public const string EarningsSeason = "earnings-season";

        public static readonly IReadOnlyList<TopicTemplate> All =
        [
            new("fed-rates", "The Fed and interest rates", "What did the Fed decide, and where are Treasury yields?",
                "The Fed's range and decisions, and the 10-year and 2-year yields",
                [TopicFacts.Fed, TopicFacts.Treasury10, TopicFacts.Treasury2], [TopicSources.Saved], [], [], [], [],
                ["the Fed changes its range", "a Fed decision is coming"], TopicEvery.Week, "fri"),
            new("inflation", "Inflation", "What are CPI and PCE inflation saying?",
                "CPI and core CPI; PCE and core PCE",
                [TopicFacts.Cpi, TopicFacts.Pce], [TopicSources.Saved], [], [], [], [],
                ["a new CPI or PCE figure", "core inflation moves"], TopicEvery.Week, "fri"),
            new("jobs", "Jobs", "What are unemployment, payrolls and jobless claims saying?",
                "Unemployment and payrolls; weekly jobless claims",
                [TopicFacts.Jobs, TopicFacts.Claims], [TopicSources.Saved], [], [], [], [],
                ["a new jobs report", "jobless claims change by a lot"], TopicEvery.Week, "fri"),
            new(EarningsSeason, "Earnings season for what I hold", "How did the companies I hold do against estimates, and what did they say about their outlook?",
                "Report dates, results against estimates, and the release's outlook quoted",
                [BriefingSections.Earnings], [TopicSources.Saved, TopicSources.Filings], ["@held"], [], ["outlook", "guidance"], [],
                ["a company I hold reports", "a company gives or changes its outlook"], TopicEvery.Week, "fri"),
            new("insiders", "Insiders in my stocks", "Are insiders buying or selling the stocks I hold or watch?",
                "Insider purchases, large sales, and several buying together",
                [BriefingSections.Insiders, BriefingSections.InsiderSales], [TopicSources.Saved], ["@all"], [], [], [],
                ["an insider buys", "an insider sells a large amount"], TopicEvery.Week, "fri"),
            new("congress", "Congress and my stocks", "Have members of Congress disclosed trades in my stocks, and has Congress voted on bills my companies lobbied on?",
                "Newly disclosed trades; votes on bills your companies' lobbying reports name",
                [BriefingSections.Congress, BriefingSections.Lobbying], [TopicSources.Saved], ["@held"], [], [], [],
                ["new trades are disclosed in a stock I hold", "a bill my company lobbied on gets a vote"], TopicEvery.Week, "mon"),
            new("dividends", "Dividends in my portfolio", "Which of my holdings declared, changed or go ex-dividend, and which split?",
                "Dividends declared or changed, ex-dividend days, and splits",
                [BriefingSections.Dividends], [TopicSources.Saved], ["@held"], [], [], [],
                ["a dividend changes", "a special dividend"], TopicEvery.Month, "mon"),
            new("ai-chips", "AI chips and export rules", "What's new on export rules for AI chips, and what do the chip companies I follow say about them?",
                "Filings' words, headlines, and a web search",
                [], [TopicSources.Filings, TopicSources.Headlines, TopicSources.Web], [], ["Semiconductors"],
                ["export controls", "export license", "export licence", "Entity List"], ["AI chip export controls rule"],
                ["a rule is proposed or takes effect", "a company says a rule affects it"], TopicEvery.Week, "fri"),
            new("banks-rates", "Banks and rates", "What are the banks I hold saying about interest rates and their lending margins?",
                "The banks' filings on margins; the Fed and Treasury yields",
                [TopicFacts.Fed, TopicFacts.Treasury10, TopicFacts.Treasury2], [TopicSources.Saved, TopicSources.Filings], [], ["Banking", "Banks"],
                ["net interest margin", "net interest income", "deposit costs"], [],
                ["a bank gives a figure for its margin", "the Fed changes its range"], TopicEvery.Month, "fri"),
            new("energy", "Energy prices", "Where are oil and gasoline prices, and what do the energy companies I hold say?",
                "Oil and gasoline prices; energy holdings' filings",
                [TopicFacts.Oil, TopicFacts.Gasoline], [TopicSources.Saved, TopicSources.Filings], [], ["Energy", "Oil & Gas", "Oil and Gas"],
                ["oil prices", "natural gas prices"], [],
                ["oil or gasoline moves by a lot", "an energy company I hold talks about prices"], TopicEvery.Week, "thu"),
        ];

        public static TopicTemplate? Find(string? key) => All.FirstOrDefault(t => t.Key == key);
    }

    /// <summary>A stock the person holds or watches, as the reading and its checks see it: names and industries, no amounts</summary>
    public record TopicStock(string Symbol, string Name, bool Owned, bool IsStock, string? Industry);

    /// <param name="LeftOut">What code took out of the reading, in plain words</param>
    public record TopicCheckResult(TopicReading Reading, List<string> LeftOut);

    /// <summary>
    /// What a reading may hold (Part 3 §1 and §3). A follow must be a stock held or watched, or one the person named in
    /// their own words; a search must pass <see cref="WebQueryCheck"/> and name no stock held or watched unless the person
    /// typed it; the schedule comes from fixed choices; nothing has a link or an address.
    /// </summary>
    public static partial class TopicReadingCheck
    {
        public const int MostFollows = 8;
        public const int MostFilingTerms = 6;
        public const int MostSearches = 3;
        public const int MostImportant = 5;
        public const int MostIgnore = 5;

        /// <param name="typed">The person's own words; "" when they typed none (a ready-made topic, the drawer)</param>
        /// <param name="privateTerms">Names and notes from the person's own data (<see cref="WebPrivateNames"/>)</param>
        /// <param name="members">Members of Congress, as "First Last"</param>
        public static TopicCheckResult Check(TopicReading reading, string typed, IReadOnlyList<TopicStock> stocks,
            IReadOnlyCollection<string> privateTerms, IReadOnlyCollection<string> members)
        {
            var left = new List<string>();
            typed ??= "";

            var title = Plain(reading.Title, 80);
            if (title.Length == 0) title = Plain(typed, 60);
            if (title.Length == 0) title = "A topic";
            var question = Plain(reading.Question, 300);
            var why = Plain(reading.Why, 200);

            var follows = new List<string>();
            foreach (var raw in reading.Follows)
            {
                var follow = (raw ?? "").Trim();
                if (follow is "@held" or "@all")
                {
                    if (!follows.Contains(follow)) follows.Add(follow);
                    continue;
                }
                var symbol = Investments.InvestmentMath.Normalize(follow);
                if (!Investments.InvestmentMath.IsSymbol(symbol) || follows.Contains(symbol)) continue;
                if (stocks.Any(s => s.Symbol == symbol) || Typed(typed, symbol))
                {
                    follows.Add(symbol);
                }
                else
                {
                    left.Add($"{symbol} isn't a stock you hold or watch, and your words don't name it, so the topic doesn't follow it.");
                }
            }
            if (follows.Count > MostFollows)
            {
                left.Add($"A topic follows at most {MostFollows} stocks: the first {MostFollows} are kept.");
                follows = follows.Take(MostFollows).ToList();
            }

            var sources = TopicSources.All.Where(s => reading.Sources.Contains(s)).ToList();
            var facts = TopicFacts.All.Where(f => reading.Facts.Contains(f)).ToList();

            var filingTerms = reading.FilingTerms.Select(t => Plain(t, 40)).Where(t => t.Length >= 2 && FilingTerm().IsMatch(t))
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(MostFilingTerms).ToList();

            var searches = new List<string>();
            foreach (var raw in reading.SearchTerms.Take(MostSearches + 2))
            {
                var term = Plain(raw, 120);
                if (term.Length == 0) continue;
                if (WebQueryCheck.Check(term, "", privateTerms, members) is string problem)
                {
                    left.Add($"The search \"{Clip(term, 60)}\" was left out: {problem}.");
                    continue;
                }
                if (NamedStock(term, stocks, typed) is string named)
                {
                    left.Add($"The search \"{Clip(term, 60)}\" was left out: it names {named}, a stock you hold or watch, and searches never do unless you typed it.");
                    continue;
                }
                if (searches.Count < MostSearches && !searches.Contains(term, StringComparer.OrdinalIgnoreCase)) searches.Add(term);
            }

            if (sources.Contains(TopicSources.Web) && searches.Count == 0)
            {
                sources.Remove(TopicSources.Web);
                if (reading.Sources.Contains(TopicSources.Web)) left.Add("No search was left that could be made, so the topic doesn't search the web.");
            }
            if (!sources.Contains(TopicSources.Web)) searches.Clear();
            if (sources.Contains(TopicSources.Filings) && (filingTerms.Count == 0 || follows.Count == 0))
            {
                sources.Remove(TopicSources.Filings);
            }
            if (sources.Contains(TopicSources.Headlines) && follows.Count == 0) sources.Remove(TopicSources.Headlines);
            if (facts.Count > 0 && !sources.Contains(TopicSources.Saved)) sources.Insert(0, TopicSources.Saved);
            if (!sources.Contains(TopicSources.Saved)) facts.Clear();
            if (sources.Count == 0)
            {
                left.Add("Nothing was left for the topic to read.");
            }

            var every = TopicEvery.All.Contains(reading.Every) ? reading.Every : TopicEvery.Week;
            var day = TopicSchedule.Days.Contains(reading.Day) ? reading.Day : "fri";

            return new TopicCheckResult(new TopicReading
            {
                Title = title,
                Question = question.Length > 0 ? question : title,
                Follows = follows,
                Why = why,
                Sources = sources,
                Facts = facts,
                FilingTerms = sources.Contains(TopicSources.Filings) ? filingTerms : [],
                SearchTerms = searches,
                ImportantIf = reading.ImportantIf.Select(t => Plain(t, 120)).Where(t => t.Length > 0).Take(MostImportant).ToList(),
                Ignore = reading.Ignore.Select(t => Plain(t, 70)).Where(t => t.Length > 0).Take(MostIgnore).ToList(),
                Every = every,
                Day = day,
                OwnEmail = reading.OwnEmail,
            }, left);
        }

        /// <summary>
        /// The stock a search names, by symbol or by its name, when the person didn't name it in their own words (in any
        /// of its forms: "Acme" names Acme Tools Inc.); else null
        /// </summary>
        public static string? NamedStock(string term, IReadOnlyList<TopicStock> stocks, string typed)
        {
            foreach (var stock in stocks)
            {
                var forms = NameForms(stock.Name);
                if (!Symbol(term, stock.Symbol) && !forms.Any(f => Phrase(term, f))) continue;
                if (!Typed(typed, stock.Symbol) && !forms.Any(f => Phrase(typed, f))) return stock.Symbol;
            }
            return null;
        }

        /// <summary>The person typed this symbol, as a word of its own</summary>
        public static bool Typed(string typed, string symbol) =>
            symbol.Length > 0 && Regex.IsMatch(typed ?? "", $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(symbol)}(?![\p{{L}}\p{{N}}])", RegexOptions.IgnoreCase);

        /// <summary>A symbol in a search, as a word of its own in capitals ("ACME export licence")</summary>
        private static bool Symbol(string text, string symbol) =>
            symbol.Length >= 2 && Regex.IsMatch(text, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(symbol)}(?![\p{{L}}\p{{N}}])");

        private static bool Phrase(string text, string phrase)
        {
            var plain = $" {WebQueryCheck.Plain(text)} ";
            var p = WebQueryCheck.Plain(phrase);
            return p.Length >= 3 && plain.Contains($" {p} ", StringComparison.Ordinal);
        }

        /// <summary>"Acme Tools Inc." as "acme tools", and its first word when it's a name of its own ("acme")</summary>
        public static List<string> NameForms(string name)
        {
            var words = WebQueryCheck.Plain(name).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
            while (words.Count > 1 && Suffixes.Contains(words[^1])) words.RemoveAt(words.Count - 1);
            if (words.Count > 0 && words[0] == "the") words.RemoveAt(0);
            var forms = new List<string>();
            if (words.Count > 0) forms.Add(string.Join(' ', words));
            if (words.Count > 1 && words[0].Length >= 4 && !Common.Contains(words[0])) forms.Add(words[0]);
            return forms;
        }

        private static readonly HashSet<string> Suffixes =
            ["inc", "incorporated", "corp", "corporation", "co", "company", "ltd", "limited", "plc", "holdings", "holding", "group", "sa", "nv", "ag", "llc", "lp", "class", "a", "b", "c"];

        private static readonly HashSet<string> Common =
        [
            "first", "american", "general", "united", "national", "global", "international", "energy", "bank", "financial", "new", "north",
            "south", "east", "west", "royal", "advanced", "applied", "digital", "health", "power", "capital", "trust", "pacific", "atlantic",
        ];

        /// <summary>One line: no control characters, links or addresses, squeezed, clipped</summary>
        public static string Plain(string? text, int most)
        {
            var line = Regex.Replace(Regex.Replace(text ?? "", @"[\p{C}]", " "), @"\s+", " ").Trim();
            line = LinkOrAddress().Replace(line, "").Trim();
            line = Regex.Replace(line, @"\s+", " ");
            return Clip(line, most);
        }

        private static string Clip(string text, int most) => text.Length <= most ? text : text[..most].TrimEnd();

        [GeneratedRegex(@"(https?://\S+|www\.\S+|\S+@\S+\.\S+|<[^>]*>)", RegexOptions.IgnoreCase)]
        private static partial Regex LinkOrAddress();

        [GeneratedRegex(@"^[\p{L}\p{N} '&\-./]+$")]
        private static partial Regex FilingTerm();
    }

    /// <summary>The reading in plain words, for the page and the drawer's card</summary>
    public static class TopicWords
    {
        public static List<string> Plain(TopicReading reading, IReadOnlyList<TopicStock> stocks)
        {
            var lines = new List<string>();
            var named = reading.Follows.Select(f => f switch
            {
                "@held" => "every stock you hold",
                "@all" => "every stock you hold or watch",
                _ => stocks.FirstOrDefault(s => s.Symbol == f) is { } s ? $"{s.Name} ({s.Symbol}{(s.Owned ? ", you hold it" : ", watch list")})" : f,
            }).ToList();
            if (named.Count > 0) lines.Add($"Follows {Join(named)}");
            if (reading.Facts.Count > 0) lines.Add($"Reads {Join([.. reading.Facts.Select(TopicFacts.Words)])}");
            if (reading.Sources.Contains(TopicSources.Filings)) lines.Add($"Reads their SEC filings for {Join([.. reading.FilingTerms.Select(t => $"\"{t}\"")])}");
            if (reading.Sources.Contains(TopicSources.Headlines)) lines.Add("Reads their headlines");
            lines.Add(reading.SearchTerms.Count > 0 ? $"Web search: {Join([.. reading.SearchTerms.Select(t => $"\"{t}\"")])}" : "No web search");
            lines.Add($"{TopicSchedule.Words(reading.Every, reading.Day)}, {(reading.OwnEmail ? "in its own email" : "in your digest")}");
            return lines;
        }

        public static string Join(IReadOnlyList<string> parts) => parts.Count switch
        {
            0 => "",
            1 => parts[0],
            2 => $"{parts[0]} and {parts[1]}",
            _ => $"{string.Join(", ", parts.Take(parts.Count - 1))} and {parts[^1]}",
        };
    }
}
