using System.Reflection;
using System.Text.Json;
using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Features.Testimonials.Commands;
using Elysian.Application.Features.Testimonials.Queries;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Elysian.Tests.Testimonials
{
    public class TestimonialTests : IDisposable
    {
        private static readonly DateTimeOffset Now = new(2026, 12, 11, 15, 0, 0, TimeSpan.Zero);
        private static readonly ElysianTenantInfo Site = TestHost.Tenant with { TemplateKey = "classic", TemplateVersion = 1 };
        private const string LiveContent = """{"theme":{"palette":"paper","accent":null,"font":"sans"},"text":{"home.heading":"Hello"},"links":{},"categories":[]}""";

        private readonly TestHost host = new();
        private readonly PlatformContext platform;
        private readonly Edge edge = new();
        private readonly List<OutgoingEmail> sent = [];
        private ElysianTenantInfo tenant = Site;
        private DateTimeOffset now = Now;

        public TestimonialTests()
        {
            platform = new PlatformContext(new DbContextOptionsBuilder<PlatformContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            platform.Tenants.Add(tenant with { });
            platform.SaveChanges();
        }

        public void Dispose()
        {
            host.Dispose();
            platform.Dispose();
        }

        // ---- Who may do what

        [Fact]
        public void Testimonials_are_part_of_every_site_and_managing_them_needs_the_site_policies()
        {
            Assert.Null(RequestModules.For(typeof(GetTestimonialsQuery)));
            Assert.Null(RequestModules.For(typeof(SubmitTestimonialCommand)));

            var requests = typeof(GetTestimonialsQuery).Assembly.GetTypes()
                .Where(t => t.Namespace?.StartsWith("Elysian.Application.Features.Testimonials.") == true
                    && t.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(MediatR.IRequest<>)))
                .ToDictionary(t => t.Name, t => t.GetCustomAttribute<AuthorizeAttribute>()?.Policy);

            // The two a client's link opens are the only ones with no policy
            Assert.Equal(["GetTestimonialRequestQuery", "SubmitTestimonialCommand"], requests.Where(r => r.Value == null).Select(r => r.Key).Order());
            Assert.Equal(PolicyNames.SiteRead, requests["GetTestimonialsQuery"]);
            Assert.All(requests.Where(r => r.Value != null && r.Key != "GetTestimonialsQuery"), r => Assert.Equal(PolicyNames.SiteWrite, r.Value));
        }

        // ---- What is published

        [Fact]
        public void Content_with_no_testimonials_is_published_exactly_as_it_was()
        {
            Assert.Same(LiveContent, SiteTestimonials.WithTestimonials(LiveContent, []));
        }

        [Fact]
        public void Shown_testimonials_ride_in_the_published_content_and_the_rest_of_it_still_reads()
        {
            var json = SiteTestimonials.WithTestimonials(LiveContent, [new("Loved <b>every</b> minute.", "Ana & Luis", "Wedding, May 2026"), new("Great.", "Ben", null)]);

            using var document = JsonDocument.Parse(json);
            var items = document.RootElement.GetProperty("testimonials").EnumerateArray().ToList();
            Assert.Equal(2, items.Count);
            Assert.Equal("Loved <b>every</b> minute.", items[0].GetProperty("quote").GetString());
            Assert.Equal("Ana & Luis", items[0].GetProperty("name").GetString());
            Assert.Equal("Wedding, May 2026", items[0].GetProperty("detail").GetString());
            Assert.Equal("Hello", SiteContentDocument.FromJson(json).Text["home.heading"]);

            // Taking the last one off leaves no key behind
            using var none = JsonDocument.Parse(SiteTestimonials.WithTestimonials(json, []));
            Assert.False(none.RootElement.TryGetProperty("testimonials", out _));
        }

        [Fact]
        public async Task Adding_one_puts_it_on_the_live_site_as_a_new_version_without_touching_the_draft()
        {
            await PublishedAsync();
            host.Context.SiteContentDrafts.Add(new SiteContentDraft { Json = """{"text":{"home.heading":"Unpublished"}}""", TemplateKey = "classic", TemplateVersion = 1 });
            await host.Context.SaveChangesAsync();

            var model = await CreateAsync("  It was\r\n\r\n\r\nwonderful.  ", " Ana   Ruiz ", "Wedding");

            Assert.True(model.OnSite);
            var item = Assert.Single(model.Items);
            Assert.Equal(("It was\n\nwonderful.", "Ana Ruiz", "Wedding", TestimonialStatuses.Shown, TestimonialSources.Owner), (item.Quote, item.Name, item.Detail, item.Status, item.Source));

            Assert.Equal(["write test 2 classic@1", "point test 2"], edge.Calls);
            Assert.Contains("\"testimonials\"", edge.Written[2]);
            Assert.Contains("Hello", edge.Written[2]);
            Assert.DoesNotContain("Unpublished", edge.Written[2]);
            Assert.Equal(2, (await platform.Tenants.SingleAsync()).ContentVersion);
            Assert.Contains("Unpublished", (await host.Context.SiteContentDrafts.SingleAsync()).Json);
        }

        [Fact]
        public async Task A_change_that_alters_nothing_on_the_site_writes_no_new_version()
        {
            await PublishedAsync();
            var added = await CreateAsync("Hidden for now.", "Ben", show: false);

            Assert.Empty(edge.Calls);
            Assert.True(added.OnSite);
            Assert.Equal(TestimonialStatuses.Hidden, added.Items[0].Status);
        }

        [Fact]
        public async Task A_site_that_was_never_published_keeps_them_for_its_first_publish()
        {
            var model = await CreateAsync("Lovely.", "Ana");

            Assert.False(model.OnSite);
            Assert.Empty(edge.Calls);
            Assert.Single(await host.Context.ShownAsync(CancellationToken.None));
        }

        [Fact]
        public async Task A_site_between_templates_is_not_republished_under_the_old_one()
        {
            await PublishedAsync();
            tenant = Site with { TemplateKey = "gallery" };

            Assert.False((await CreateAsync("Lovely.", "Ana")).OnSite);
            Assert.Empty(edge.Calls);
        }

        [Fact]
        public async Task A_site_published_before_it_changed_template_gets_them_as_a_version_of_the_template_it_is_on()
        {
            // One that changed when a change didn't yet publish the wording again
            await PublishedAsync();
            var templates = Sites.SiteTemplateChangeTests.Catalog;
            var gallery = templates.Find("gallery", 1)!;
            tenant = Site with { TemplateKey = "gallery" };
            await CreateAsync("Lovely.", "Ana");
            Assert.Empty(edge.Calls);

            Assert.True(await Publisher(templates).PublishAsync(CancellationToken.None));
            Assert.Equal(["write test 2 gallery@1", "point test 2"], edge.Calls);
            var content = SiteContentDocument.FromJson(edge.Written[2]);
            Assert.Equal("Hello", content.Text["home.heading"]);
            Assert.NotNull(gallery.FindPalette(content.Theme.Palette));
            Assert.Equal(["Ana"], Names(edge.Written[2]));

            // And from then on it is like any other
            Assert.True(await Publisher(templates).PublishAsync(CancellationToken.None));
            Assert.Equal(2, edge.Calls.Count);
        }

        [Fact]
        public async Task The_edge_failing_keeps_the_testimonial_and_says_it_is_not_on_the_site()
        {
            await PublishedAsync();
            edge.FailWrites = true;

            var model = await CreateAsync("Lovely.", "Ana");

            Assert.False(model.OnSite);
            Assert.Single(model.Items);
            Assert.Null((await platform.Tenants.SingleAsync()).ContentVersion);
        }

        [Fact]
        public async Task Hiding_showing_reordering_and_deleting_each_update_the_site()
        {
            await PublishedAsync();
            var a = (await CreateAsync("First.", "A")).Items.Single().TestimonialId;
            var b = (await CreateAsync("Second.", "B")).Items.Single(i => i.Name == "B").TestimonialId;
            Assert.Equal(["A", "B"], await ShownNamesAsync());

            await Send(new ReorderTestimonialsCommandHandler(host.Context, Clock(), Publisher()), new ReorderTestimonialsCommand([b, a]));
            Assert.Equal(["B", "A"], await ShownNamesAsync());
            Assert.Equal(["B", "A"], Names(edge.Written[edge.Written.Keys.Max()]));

            await Send(new SetTestimonialStatusCommandHandler(host.Context, Clock(), Publisher()), new SetTestimonialStatusCommand(b, "hidden"));
            Assert.Equal(["A"], Names(edge.Written[edge.Written.Keys.Max()]));

            // Shown again, it goes last
            await Send(new SetTestimonialStatusCommandHandler(host.Context, Clock(), Publisher()), new SetTestimonialStatusCommand(b, "Shown"));
            Assert.Equal(["A", "B"], Names(edge.Written[edge.Written.Keys.Max()]));

            var after = await Send(new DeleteTestimonialCommandHandler(host.Context, Clock(), Publisher()), new DeleteTestimonialCommand(a));
            Assert.Equal(["B"], after.Items.Select(i => i.Name));
            Assert.Equal(["B"], Names(edge.Written[edge.Written.Keys.Max()]));
            Assert.True(after.OnSite);
        }

        [Fact]
        public async Task A_site_shows_at_most_twenty_four()
        {
            for (var i = 0; i < Testimonial.MaxShown; i++)
            {
                host.Context.Testimonials.Add(new Testimonial { TestimonialId = Guid.NewGuid(), Quote = "q", Name = $"n{i}", Status = TestimonialStatuses.Shown, Source = TestimonialSources.Owner, SortOrder = i });
            }
            await host.Context.SaveChangesAsync();

            var refused = await Assert.ThrowsAsync<ConflictException>(() => CreateAsync("One more.", "Extra"));
            Assert.Equal(SiteTestimonials.TooMany, refused.Message);
            // Kept hidden, it is still welcome
            Assert.Equal(Testimonial.MaxShown + 1, (await CreateAsync("One more.", "Extra", show: false)).Items.Count);
        }

        [Theory]
        [InlineData(null, "Ana", null)]
        [InlineData("   ", "Ana", null)]
        [InlineData("Lovely.", " ", null)]
        [InlineData("Lovely.", "Ana\nRuiz", null)]
        [InlineData("Lovely.", "Ana", "Wedding\tMay\u0007")]
        public void Words_that_cannot_be_shown_are_refused(string? quote, string? name, string? detail)
        {
            Assert.False(new CreateTestimonialCommandValidator().Validate(new CreateTestimonialCommand(quote, name, detail)).IsValid);
        }

        [Fact]
        public void The_longest_quote_is_a_thousand_characters()
        {
            var validator = new CreateTestimonialCommandValidator();
            Assert.True(validator.Validate(new CreateTestimonialCommand(new string('a', 1000), "Ana")).IsValid);
            Assert.False(validator.Validate(new CreateTestimonialCommand(new string('a', 1001), "Ana")).IsValid);
            Assert.False(validator.Validate(new CreateTestimonialCommand("ok", new string('n', 81))).IsValid);
        }

        // ---- Asking a client

        [Fact]
        public async Task Asking_emails_a_link_that_only_its_holder_can_answer_once_and_the_answer_waits()
        {
            await PublishedAsync();
            AddHost("www.example.com");

            var model = await AskAsync("Ana Ruiz", " Ana@Example.com ", "Thank <b>you</b> for a lovely day!");

            var asked = Assert.Single(model.Asked);
            Assert.Equal(("Ana Ruiz", "ana@example.com", Now.AddDays(60)), (asked.Name, asked.Email, asked.ExpiresAt));
            var email = Assert.Single(sent);
            Assert.Equal("ana@example.com", email.To);
            Assert.Contains("Thank &lt;b&gt;you&lt;/b&gt; for a lovely day!", email.HtmlBody);
            Assert.DoesNotContain("<b>you</b>", email.HtmlBody);

            var link = System.Text.RegularExpressions.Regex.Match(email.TextBody!, @"https://www\.example\.com/client/testimonial#([A-Za-z0-9_-]{43})");
            Assert.True(link.Success);
            var token = link.Groups[1].Value;
            // Only the hash is kept
            var row = await host.Context.TestimonialRequests.SingleAsync();
            Assert.NotEqual(token, row.TokenHash);
            Assert.Equal(64, row.TokenHash.Length);

            Assert.Equal("Ana Ruiz", (await OpenAsync(token)).Name);
            await Assert.ThrowsAsync<NotFoundException>(() => OpenAsync(token[..42] + (token[42] == 'A' ? 'B' : 'A')));
            await Assert.ThrowsAsync<NotFoundException>(() => OpenAsync("not-a-token"));

            Assert.True(await SubmitAsync(token, "You made us feel <i>at ease</i>.", "Ana & Luis", "Wedding"));

            var waiting = Assert.Single((await ListAsync()).Items);
            Assert.Equal((TestimonialStatuses.Waiting, TestimonialSources.Client, "You made us feel <i>at ease</i>.", Now), (waiting.Status, waiting.Source, waiting.Quote, waiting.SubmittedAt));
            // Nothing a client writes reaches the site by itself
            Assert.Empty(await host.Context.ShownAsync(CancellationToken.None));
            Assert.Empty(edge.Calls);
            Assert.Empty((await ListAsync()).Asked);

            // The link is spent
            await Assert.ThrowsAsync<NotFoundException>(() => OpenAsync(token));
            await Assert.ThrowsAsync<NotFoundException>(() => SubmitAsync(token, "Again.", "Ana"));

            // Showing it is the approval
            await Send(new SetTestimonialStatusCommandHandler(host.Context, Clock(), Publisher()), new SetTestimonialStatusCommand(waiting.TestimonialId, "shown"));
            Assert.Equal(["Ana & Luis"], Names(edge.Written[edge.Written.Keys.Max()]));
        }

        [Fact]
        public async Task A_link_stops_working_after_sixty_days_or_when_it_is_taken_back()
        {
            AddHost("www.example.com");
            await AskAsync("Ana", "ana@example.com");
            var token = Token(sent[0]);

            now = Now.AddDays(60).AddSeconds(1);
            await Assert.ThrowsAsync<NotFoundException>(() => OpenAsync(token));
            await Assert.ThrowsAsync<NotFoundException>(() => SubmitAsync(token, "Late.", "Ana"));

            now = Now;
            var requestId = (await ListAsync()).Asked.Single().RequestId;
            await new CancelTestimonialRequestCommandHandler(host.Context, Clock(), Publisher()).Handle(new CancelTestimonialRequestCommand(requestId), CancellationToken.None);
            await Assert.ThrowsAsync<NotFoundException>(() => OpenAsync(token));
        }

        [Fact]
        public async Task Another_site_cannot_open_or_answer_a_link()
        {
            AddHost("www.example.com");
            await AskAsync("Ana", "ana@example.com");
            var token = Token(sent[0]);

            var (other, _) = host.AsTenant(new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Another Site" });
            await Assert.ThrowsAsync<NotFoundException>(() =>
                new GetTestimonialRequestQueryHandler(other, Clock()).Handle(new GetTestimonialRequestQuery(token), CancellationToken.None));
            await Assert.ThrowsAsync<NotFoundException>(() =>
                new SubmitTestimonialCommandHandler(other, Clock()).Handle(new SubmitTestimonialCommand(token, "Hi.", "Ana"), CancellationToken.None));
            Assert.Empty(await other.Testimonials.ToListAsync());
        }

        [Fact]
        public async Task A_bot_that_fills_the_hidden_field_is_told_it_worked_and_nothing_is_kept()
        {
            AddHost("www.example.com");
            await AskAsync("Ana", "ana@example.com");

            Assert.True(await new SubmitTestimonialCommandHandler(host.Context, Clock())
                .Handle(new SubmitTestimonialCommand(Token(sent[0]), "Buy now.", "Bot", Website: "https://spam.example"), CancellationToken.None));
            Assert.Empty(await host.Context.Testimonials.ToListAsync());
            // The real client can still answer
            Assert.Equal("Ana", (await OpenAsync(Token(sent[0]))).Name);
        }

        [Fact]
        public async Task A_site_with_no_address_cannot_ask_and_an_email_that_fails_leaves_no_request()
        {
            var refused = await Assert.ThrowsAsync<ConflictException>(() => AskAsync("Ana", "ana@example.com"));
            Assert.Equal(AskForTestimonialCommandHandler.NoAddress, refused.Message);
            Assert.False((await ListAsync()).CanAsk);

            AddHost("www.example.com");
            Assert.True((await ListAsync()).CanAsk);
            await Assert.ThrowsAsync<InvalidOperationException>(() => AskAsync("Ana", "ana@example.com", fail: true));
            Assert.Empty(await host.Context.TestimonialRequests.ToListAsync());
        }

        [Fact]
        public void What_a_client_writes_is_never_in_a_request_log()
        {
            Assert.DoesNotContain("secret words", new SubmitTestimonialCommand("token-value", "secret words", "Ana").ToString());
            Assert.DoesNotContain("token-value", new SubmitTestimonialCommand("token-value", "secret words", "Ana").ToString());
            Assert.DoesNotContain("token-value", new GetTestimonialRequestQuery("token-value").ToString());
            Assert.DoesNotContain("ana@example.com", new AskForTestimonialCommand("Ana", "ana@example.com").ToString());
        }

        // ---- Helpers

        private TimeProvider Clock()
        {
            var clock = new Mock<TimeProvider>();
            clock.Setup(c => c.GetUtcNow()).Returns(() => now);
            return clock.Object;
        }

        private SiteExtrasPublisher Publisher(SiteTemplateCatalog? templates = null)
        {
            var accessor = new Mock<IMultiTenantContextAccessor<ElysianTenantInfo>>();
            accessor.Setup(a => a.MultiTenantContext).Returns(() => new MultiTenantContext<ElysianTenantInfo>(tenant));
            return new SiteExtrasPublisher(host.Context, platform, edge, accessor.Object, NullLogger<SiteExtrasPublisher>.Instance, templates);
        }

        private async Task PublishedAsync()
        {
            host.Context.SiteContentVersions.Add(new SiteContentVersion { Version = 1, Json = LiveContent, TemplateKey = "classic", TemplateVersion = 1 });
            await host.Context.SaveChangesAsync();
        }

        private void AddHost(string name)
        {
            host.Context.TenantDomains.Add(new TenantDomain { Host = name, Kind = TenantDomainKinds.Custom, Status = TenantDomainStatuses.Active, IsPrimary = true });
            host.Context.SaveChanges();
        }

        private static Task<TestimonialsModel> Send<TRequest>(MediatR.IRequestHandler<TRequest, TestimonialsModel> handler, TRequest request)
            where TRequest : MediatR.IRequest<TestimonialsModel> => handler.Handle(request, CancellationToken.None);

        private Task<TestimonialsModel> CreateAsync(string quote, string name, string? detail = null, bool show = true) =>
            Send(new CreateTestimonialCommandHandler(host.Context, Clock(), Publisher()), new CreateTestimonialCommand(quote, name, detail, show));

        private Task<TestimonialsModel> ListAsync() =>
            new GetTestimonialsQueryHandler(host.Context, Clock(), Publisher()).Handle(new GetTestimonialsQuery(), CancellationToken.None);

        private async Task<List<string>> ShownNamesAsync() => [.. (await host.Context.ShownAsync(CancellationToken.None)).Select(t => t.Name)];

        private static List<string> Names(string contentJson)
        {
            using var document = JsonDocument.Parse(contentJson);
            return document.RootElement.TryGetProperty("testimonials", out var list) ? [.. list.EnumerateArray().Select(t => t.GetProperty("name").GetString()!)] : [];
        }

        private Task<TestimonialsModel> AskAsync(string name, string email, string? note = null, bool fail = false)
        {
            var emails = new Mock<IEmailService>();
            emails.Setup(e => e.SendAsync(It.IsAny<OutgoingEmail>(), It.IsAny<CancellationToken>()))
                .Returns((OutgoingEmail email, CancellationToken _) =>
                {
                    if (fail)
                    {
                        throw new InvalidOperationException("The email service could not be reached.");
                    }
                    sent.Add(email);
                    return Task.FromResult<string?>("email-1");
                });
            var resend = new Mock<ITenantSettings<ResendSettings>>();
            resend.Setup(r => r.Value).Returns(new ResendSettings { ToEmailAddress = "owner@example.com" });
            var accessor = new Mock<IMultiTenantContextAccessor<ElysianTenantInfo>>();
            accessor.Setup(a => a.MultiTenantContext).Returns(() => new MultiTenantContext<ElysianTenantInfo>(tenant));

            return new AskForTestimonialCommandHandler(host.Context, emails.Object, resend.Object, accessor.Object, Clock(), Publisher())
                .Handle(new AskForTestimonialCommand(name, email, note), CancellationToken.None);
        }

        private static string Token(OutgoingEmail email) => System.Text.RegularExpressions.Regex.Match(email.TextBody!, "#([A-Za-z0-9_-]{43})").Groups[1].Value;

        private Task<TestimonialAskModel> OpenAsync(string token) =>
            new GetTestimonialRequestQueryHandler(host.Context, Clock()).Handle(new GetTestimonialRequestQuery(token), CancellationToken.None);

        private Task<bool> SubmitAsync(string token, string quote, string name, string? detail = null) =>
            new SubmitTestimonialCommandHandler(host.Context, Clock()).Handle(new SubmitTestimonialCommand(token, quote, name, detail), CancellationToken.None);

        private sealed class Edge : ISiteContentEdge
        {
            public List<string> Calls { get; } = [];
            public Dictionary<int, string> Written { get; } = [];
            public bool FailWrites { get; set; }

            public Task WriteVersionAsync(string tenantIdentifier, int version, string templateKey, int templateVersion, string json, CancellationToken cancellationToken)
            {
                if (FailWrites)
                {
                    throw new InvalidOperationException("The edge store could not be reached.");
                }
                Calls.Add($"write {tenantIdentifier} {version} {templateKey}@{templateVersion}");
                Written[version] = json;
                return Task.CompletedTask;
            }

            public Task PointToVersionAsync(string tenantIdentifier, int version, CancellationToken cancellationToken)
            {
                Calls.Add($"point {tenantIdentifier} {version}");
                return Task.CompletedTask;
            }
        }
    }
}
