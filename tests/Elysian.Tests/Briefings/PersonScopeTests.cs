using System.Security.Claims;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Identity;
using Elysian.Tests.Assistant;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace Elysian.Tests.Briefings
{
    public class PersonScopeTests
    {
        private static (PersonScope Scope, ClaimsPrincipalAccessor Accessor) Make()
        {
            var services = new ServiceCollection();
            services.AddScoped<ISender>(_ => new QuerySender());
            var accessor = new ClaimsPrincipalAccessor();
            return (new PersonScope(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), accessor), accessor);
        }

        [Fact]
        public void A_briefing_run_carries_the_persons_id_and_nothing_else()
        {
            var principal = PersonScope.Principal("person-1");

            Assert.True(principal.Identity?.IsAuthenticated);
            Assert.Equal(PersonScopeClaims.AuthenticationType, principal.Identity?.AuthenticationType);
            Assert.Equal(2, principal.Claims.Count());
            Assert.Equal("person-1", principal.FindFirst(ClaimTypes.NameIdentifier)?.Value);
            Assert.Equal("true", principal.FindFirst(PersonScopeClaims.BriefingRun)?.Value);
            // No address or name: a run can't claim an invitation made for an address, or look like anyone else
            Assert.Null(principal.FindFirst(ClaimTypes.Email));
            Assert.Null(principal.FindFirst(ClaimTypes.Name));
            Assert.Empty(principal.FindAll(ClaimTypes.Role));
        }

        [Fact]
        public async Task The_work_runs_as_the_person_and_the_person_is_gone_after()
        {
            var (scope, accessor) = Make();
            string? inside = null;

            var sent = await scope.RunAsync("person-1", (sender, _) =>
            {
                inside = accessor.UserId;
                return Task.FromResult(sender);
            }, default);

            Assert.Equal("person-1", inside);
            Assert.IsType<QuerySender>(sent);
            Assert.Null(accessor.Principal);
        }

        [Fact]
        public async Task The_person_is_gone_after_work_that_failed()
        {
            var (scope, accessor) = Make();

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                scope.RunAsync<int>("person-1", (_, _) => throw new InvalidOperationException("failed"), default));

            Assert.Null(accessor.Principal);
        }

        [Fact]
        public async Task It_never_runs_inside_someone_elses_request()
        {
            var (scope, accessor) = Make();
            accessor.Principal = TestHost.Principal("someone-signed-in", "someone@example.com");

            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => scope.RunAsync("person-1", (_, _) => Task.FromResult(1), default));

            Assert.Contains("nobody is signed in", refused.Message);
            Assert.Equal("someone-signed-in", accessor.UserId);
        }

        [Fact]
        public async Task Each_person_gets_a_scope_of_their_own()
        {
            var (scope, _) = Make();

            var first = await scope.RunAsync("person-1", (sender, _) => Task.FromResult(sender), default);
            var second = await scope.RunAsync("person-2", (sender, _) => Task.FromResult(sender), default);

            Assert.NotSame(first, second);
        }
    }
}
