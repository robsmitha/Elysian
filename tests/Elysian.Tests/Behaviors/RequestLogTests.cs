using Elysian.Application.Behaviors;
using Elysian.Application.Interfaces;
using Elysian.Tests.Investments;
using MediatR;
using Microsoft.Extensions.Logging;
using Moq;

namespace Elysian.Tests.Behaviors
{
    /// <summary>
    /// The pipeline logs a request by name, who sent it and how long it took, never what it carries. Before, it wrote
    /// each request's ToString, and a record's ToString is every field: assistant questions, a Plaid public token,
    /// visitors' messages and amounts reached the logs unless the request hid them itself.
    /// </summary>
    public class RequestLogTests
    {
        // Made up; each would be a leak if any log line held it
        private sealed record SampleCommand(string Question, string PublicToken, decimal Amount, string Email) : IRequest<int>;

        private static readonly SampleCommand Sample = new(
            "Can I afford the Example Coffee habit?", "public-sandbox-0000-test", 4321.09m, "visitor@example.com");

        private static readonly string[] Carried = ["Example Coffee", "public-sandbox-0000-test", "4321", "4,321", "visitor@example.com", "Question", "PublicToken"];

        private static ILogger<T> Logger<T>(LineLogger lines) => new LoggerFactory([lines]).CreateLogger<T>();

        private static IClaimsPrincipalAccessor SignedIn()
        {
            var who = new Mock<IClaimsPrincipalAccessor>();
            who.SetupGet(w => w.IsAuthenticated).Returns(true);
            who.SetupGet(w => w.UserId).Returns("user-1");
            who.SetupGet(w => w.Claims).Returns(new Dictionary<string, string> { ["email"] = "owner@example.com" });
            return who.Object;
        }

        [Fact]
        public async Task A_request_is_logged_by_name_and_user_without_what_it_carries()
        {
            var lines = new LineLogger();
            var behavior = new LoggingBehavior<SampleCommand, int>(Logger<SampleCommand>(lines), SignedIn());

            var result = await behavior.Handle(Sample, _ => Task.FromResult(7), CancellationToken.None);

            Assert.Equal(7, result);
            var line = Assert.Single(lines.Lines);
            Assert.Equal("Application Request [User: user-1, RequestName: SampleCommand]", line);
            Assert.DoesNotContain("owner@example.com", line);
        }

        [Fact]
        public async Task A_slow_request_is_warned_about_by_name_and_time_without_what_it_carries()
        {
            var lines = new LineLogger();
            var behavior = new PerformanceBehavior<SampleCommand, int>(Logger<SampleCommand>(lines));

            await behavior.Handle(Sample, async ct => { await Task.Delay(520, ct); return 7; }, CancellationToken.None);

            var line = Assert.Single(lines.Lines);
            Assert.Matches(@"^Application Long Running Request: SampleCommand \(\d+ milliseconds\)$", line);
            Assert.All(Carried, text => Assert.DoesNotContain(text, line));
        }

        [Fact]
        public async Task A_quick_request_isnt_warned_about()
        {
            var lines = new LineLogger();
            var behavior = new PerformanceBehavior<SampleCommand, int>(Logger<SampleCommand>(lines));

            await behavior.Handle(Sample, _ => Task.FromResult(7), CancellationToken.None);

            Assert.Empty(lines.Lines);
        }

        [Fact]
        public async Task Signed_out_is_logged_as_anonymous()
        {
            var lines = new LineLogger();
            var behavior = new LoggingBehavior<SampleCommand, int>(Logger<SampleCommand>(lines), new Mock<IClaimsPrincipalAccessor>().Object);

            await behavior.Handle(Sample, _ => Task.FromResult(7), CancellationToken.None);

            var line = Assert.Single(lines.Lines);
            Assert.Equal("Application Request [User: Anonymous, RequestName: SampleCommand]", line);
            Assert.All(Carried, text => Assert.DoesNotContain(text, line));
        }
    }
}
