using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Studio.Commands;
using Elysian.Application.Interfaces;
using Elysian.Domain.Platforms;
using MediatR;
using Moq;

namespace Elysian.Tests.Studio
{
    /// <summary>Contracts, invoices and the client page: a photographer's site has them all, a stay's has contracts (its agreements), a shop's has invoices, and each is refused every request about the others</summary>
    public class StudioPartTests
    {
        private static readonly Type[] Requests = [.. typeof(RequestModules).Assembly.GetTypes()
            .Where(t => t is { IsAbstract: false, IsInterface: false } && t.GetInterfaces().Any(i => i == typeof(IBaseRequest)))];

        public static IEnumerable<object[]> Platforms() => PlatformCatalog.All.Select(p => new object[] { p.Key });

        [Theory]
        [MemberData(nameof(Platforms))]
        public async Task Every_request_of_a_part_is_open_or_refused_by_the_kind_of_site(string platform)
        {
            string[] has = platform switch
            {
                PlatformNames.Stays => [StudioPartNames.Contracts],
                PlatformNames.Shop => [StudioPartNames.Invoices],
                _ => [.. StudioPartNames.All],
            };
            var parts = Requests.Where(t => RequestModules.StudioPartOf(t) != null).ToList();
            Assert.Equal(StudioPartNames.All.Order(), parts.Select(t => RequestModules.StudioPartOf(t)!).Distinct().Order());

            foreach (var type in parts)
            {
                Assert.True(await Passes(type, platform) == has.Contains(RequestModules.StudioPartOf(type)!), $"{type.Name} on {platform}");
            }
        }

        [Fact]
        public async Task The_inbox_people_and_emails_are_on_every_kind_and_a_site_with_no_platform_keeps_everything()
        {
            foreach (var platform in PlatformCatalog.All)
            {
                Assert.True(await Passes(typeof(GetEmailStepsQuery), platform.Key));
            }
            foreach (var type in Requests.Where(t => RequestModules.StudioPartOf(t) != null))
            {
                Assert.True(await Passes(type, null));
            }
        }

        [Theory]
        [InlineData(null, "Someone with that email is already in your contacts.")]
        [InlineData(PlatformNames.Stays, "Someone with that email is already in your guest list.")]
        [InlineData(PlatformNames.Shop, "Someone with that email is already in your customer list.")]
        public async Task A_person_already_known_is_said_in_the_sites_own_words(string? platform, string says)
        {
            using var host = new TestHost();
            var add = new CreateStudioContactCommandHandler(host.Context, TestHost.InSandbox(platform));
            await add.Handle(new CreateStudioContactCommand("Ana", "ana@example.com"), default);
            Assert.Equal(says, (await Assert.ThrowsAsync<ConflictException>(() => add.Handle(new CreateStudioContactCommand("Ana", "ana@example.com"), default))).Message);
        }

        private static async Task<bool> Passes(Type request, string? platform)
        {
            var response = request.GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IRequest<>))?.GetGenericArguments()[0] ?? typeof(Unit);
            var run = typeof(StudioPartTests).GetMethod(nameof(RunAsync), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.MakeGenericMethod(request, response);
            return await (Task<bool>)run.Invoke(null, [platform])!;
        }

        private static async Task<bool> RunAsync<TRequest, TResponse>(string? platform) where TRequest : notnull
        {
            var modules = new Mock<ITenantModuleService>();
            modules.Setup(m => m.IsEnabledAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            // Only the request's type is looked at, so none of it is filled in
            var request = (TRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(TRequest));
            try
            {
                await new ModuleBehavior<TRequest, TResponse>(modules.Object, TestHost.InSandbox(platform)).Handle(request, _ => Task.FromResult(default(TResponse)!), default);
                return true;
            }
            catch (ModuleNotEnabledException)
            {
                return false;
            }
        }
    }
}
