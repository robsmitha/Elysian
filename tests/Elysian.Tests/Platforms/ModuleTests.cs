using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking.Queries;
using Elysian.Application.Features.Contact.Commands;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using MediatR;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Elysian.Tests.Platforms
{
    public class ModuleTests
    {
        private static readonly Type[] RequestTypes = typeof(RequestModules).Assembly.GetTypes()
            .Where(t => t is { IsAbstract: false, IsInterface: false }
                && t.GetInterfaces().Any(i => i == typeof(IBaseRequest)))
            .ToArray();

        [Fact]
        public void Every_feature_folder_is_assigned_a_module_or_marked_core()
        {
            var features = RequestTypes.Select(RequestModules.FeatureOf).Where(f => f != null).Distinct().ToList();

            Assert.NotEmpty(features);
            var unlisted = features.Where(f => !RequestModules.FeatureModules.ContainsKey(f!)).ToList();
            Assert.True(unlisted.Count == 0, $"Add these features to RequestModules.FeatureModules: {string.Join(", ", unlisted)}");
        }

        [Fact]
        public void Every_request_lives_in_a_feature_folder()
        {
            var outside = RequestTypes.Where(t => RequestModules.FeatureOf(t) == null).Select(t => t.FullName).ToList();

            Assert.True(outside.Count == 0, $"Requests outside Features can't be gated by module: {string.Join(", ", outside)}");
        }

        [Fact]
        public void Mapped_modules_are_known_modules()
        {
            var unknown = RequestModules.FeatureModules.Values.Where(m => m != null && !ModuleNames.All.Contains(m)).ToList();

            Assert.Empty(unknown);
        }

        [Fact]
        public void A_request_takes_the_module_of_its_feature_folder()
        {
            Assert.Equal(ModuleNames.Booking, RequestModules.For(typeof(GetBookingAvailabilityQuery)));
            Assert.Null(RequestModules.For(typeof(SendContactMessageCommand)));
        }

        [Fact]
        public void The_attribute_overrides_the_feature_folder()
        {
            Assert.Equal(ModuleNames.Finance, RequestModules.For(typeof(MarkedRequest)));
            Assert.Null(RequestModules.For(typeof(OpenRequest)));
        }

        [Fact]
        public void Photography_includes_photos_and_sells_booking_and_instagram()
        {
            var platform = PlatformCatalog.Find("Photography")!;

            Assert.Equal([ModuleNames.Photos], platform.IncludedModules);
            Assert.True(platform.Offers(ModuleNames.Booking));
            Assert.True(platform.Offers(ModuleNames.Instagram));
            Assert.True(platform.Offers(ModuleNames.Delivery));
            Assert.False(platform.Offers(ModuleNames.Finance));
            Assert.Null(PlatformCatalog.Find("unknown"));
        }

        [Fact]
        public void Stays_includes_photos_and_stays_and_no_part_of_a_photographers_booking()
        {
            var platform = PlatformCatalog.Find("stays")!;

            Assert.Equal([ModuleNames.Photos, ModuleNames.Stays], platform.IncludedModules);
            Assert.True(platform.HasCloudRuntime);
            Assert.True(platform.Offers(ModuleNames.Studio));
            Assert.False(platform.Offers(ModuleNames.Booking));
            Assert.False(platform.Offers(ModuleNames.Delivery));
            // And a photographer's site can't be given stays
            Assert.False(PlatformCatalog.Photography.Offers(ModuleNames.Stays));
        }

        [Fact]
        public void A_shop_includes_photos_and_its_own_details_and_sells_ordering_and_services()
        {
            var platform = PlatformCatalog.Find("shop")!;

            // A business that wants only a website has only this
            Assert.Equal([ModuleNames.Photos, ModuleNames.Business], platform.IncludedModules);
            Assert.True(platform.HasCloudRuntime);
            Assert.True(platform.Offers(ModuleNames.Shop));
            Assert.True(platform.Offers(ModuleNames.Services));
            Assert.True(platform.Offers(ModuleNames.Instagram));
            Assert.True(platform.Offers(ModuleNames.Studio));
            // Nothing of a photographer's or of a rental's
            Assert.False(platform.Offers(ModuleNames.Booking));
            Assert.False(platform.Offers(ModuleNames.Delivery));
            Assert.False(platform.Offers(ModuleNames.Stays));
            // And neither of those can be given a shop's
            foreach (var other in new[] { PlatformCatalog.Photography, PlatformCatalog.Stays })
            {
                Assert.False(other.Offers(ModuleNames.Business));
                Assert.False(other.Offers(ModuleNames.Shop));
                Assert.False(other.Offers(ModuleNames.Services));
            }
            // What existing platforms include and sell is exactly what it was
            Assert.Equal([ModuleNames.Photos], PlatformCatalog.Photography.IncludedModules);
            Assert.Equal([ModuleNames.Booking, ModuleNames.Instagram, ModuleNames.Delivery, ModuleNames.Studio], PlatformCatalog.Photography.AddOnModules);
            Assert.Equal([ModuleNames.Photos, ModuleNames.Stays], PlatformCatalog.Stays.IncludedModules);
            Assert.Equal([ModuleNames.Instagram, ModuleNames.Studio], PlatformCatalog.Stays.AddOnModules);
        }

        [Fact]
        public void Payments_and_the_calendar_are_open_to_a_site_with_booking_or_with_stays()
        {
            var payments = typeof(Elysian.Application.Features.Payments.CheckPaymentAccountCommand);
            var calendar = typeof(Elysian.Application.Features.GoogleCalendar.Commands.CheckGoogleCalendarHealthCommand);

            // Its own module is still the first, which is what a refusal names
            Assert.Equal(ModuleNames.Booking, RequestModules.For(payments));
            Assert.Equal([ModuleNames.Booking, ModuleNames.Stays, ModuleNames.Shop], RequestModules.AnyOf(payments));
            // A business that books services may follow its calendar too
            Assert.Equal([ModuleNames.Booking, ModuleNames.Stays, ModuleNames.Services], RequestModules.AnyOf(calendar));

            // Sessions themselves stay a photographer's
            Assert.Equal([ModuleNames.Booking], RequestModules.AnyOf(typeof(GetBookingAvailabilityQuery)));
            Assert.Empty(RequestModules.AnyOf(typeof(SendContactMessageCommand)));
            Assert.Equal([ModuleNames.Finance], RequestModules.AnyOf(typeof(MarkedRequest)));
            Assert.Empty(RequestModules.AnyOf(typeof(OpenRequest)));
        }

        [Theory]
        [InlineData(ModuleNames.Booking, true)]
        [InlineData(ModuleNames.Stays, true)]
        [InlineData(ModuleNames.Photos, false)]
        public async Task A_request_open_to_two_modules_passes_with_either_and_is_refused_with_neither(string has, bool passes)
        {
            using var host = new TestHost();
            host.Context.TenantModules.Add(new TenantModule { ModuleKey = has, Status = TenantModuleStatus.Active });
            await host.Context.SaveChangesAsync();
            var behavior = new ModuleBehavior<Elysian.Application.Features.Payments.CheckPaymentAccountCommand, string>(Service(host, enforce: true));
            var handled = false;

            var send = () => behavior.Handle(new Elysian.Application.Features.Payments.CheckPaymentAccountCommand(),
                _ => { handled = true; return Task.FromResult("ok"); }, CancellationToken.None);

            if (passes)
            {
                await send();
            }
            else
            {
                Assert.Equal(ModuleNames.Booking, (await Assert.ThrowsAsync<ModuleNotEnabledException>(send)).Module);
            }
            Assert.Equal(passes, handled);
        }

        [Fact]
        public async Task A_sessions_request_is_refused_for_a_site_with_stays_alone()
        {
            using var host = new TestHost();
            host.Context.TenantModules.Add(new TenantModule { ModuleKey = ModuleNames.Stays, Status = TenantModuleStatus.Active });
            await host.Context.SaveChangesAsync();

            await Assert.ThrowsAsync<ModuleNotEnabledException>(() =>
                new ModuleBehavior<GetBookingAvailabilityQuery, string>(Service(host, enforce: true))
                    .Handle(new GetBookingAvailabilityQuery("mini", 2027, 1), _ => Task.FromResult("never"), CancellationToken.None));
        }

        [Fact]
        public async Task Nothing_is_refused_while_enforcement_is_off()
        {
            using var host = new TestHost();
            var service = Service(host, enforce: false);

            Assert.True(await service.IsEnabledAsync(ModuleNames.Booking));
            await Behavior(service).Handle(new GatedRequest(), _ => Task.FromResult(Unit.Value), CancellationToken.None);
        }

        [Fact]
        public async Task A_module_the_tenant_lacks_is_refused_before_the_handler_runs()
        {
            using var host = new TestHost();
            var service = Service(host, enforce: true);
            var handled = false;

            var exception = await Assert.ThrowsAsync<ModuleNotEnabledException>(() =>
                Behavior(service).Handle(new GatedRequest(), _ => { handled = true; return Task.FromResult(Unit.Value); }, CancellationToken.None));

            Assert.Equal(ModuleNames.Finance, exception.Module);
            Assert.IsAssignableFrom<ForbiddenAccessException>(exception);
            Assert.False(handled);
        }

        [Theory]
        [InlineData(TenantModuleStatus.Active, true)]
        [InlineData(TenantModuleStatus.Trial, true)]
        [InlineData(TenantModuleStatus.Suspended, false)]
        public async Task Only_active_and_trial_modules_are_usable(TenantModuleStatus status, bool expected)
        {
            using var host = new TestHost();
            host.Context.TenantModules.Add(new TenantModule { ModuleKey = ModuleNames.Finance, Status = status });
            await host.Context.SaveChangesAsync();

            Assert.Equal(expected, await Service(host, enforce: true).IsEnabledAsync(ModuleNames.Finance));
        }

        [Fact]
        public async Task Requests_outside_any_module_always_pass()
        {
            using var host = new TestHost();
            var handled = false;

            await new ModuleBehavior<OpenRequest, Unit>(Service(host, enforce: true))
                .Handle(new OpenRequest(), _ => { handled = true; return Task.FromResult(Unit.Value); }, CancellationToken.None);

            Assert.True(handled);
        }

        [Fact]
        public async Task Modules_are_cached_per_tenant_until_invalidated()
        {
            using var host = new TestHost();
            var service = Service(host, enforce: true);
            Assert.False(await service.IsEnabledAsync(ModuleNames.Finance));

            host.Context.TenantModules.Add(new TenantModule { ModuleKey = ModuleNames.Finance, Status = TenantModuleStatus.Active });
            await host.Context.SaveChangesAsync();

            Assert.False(await service.IsEnabledAsync(ModuleNames.Finance));
            service.Invalidate();
            Assert.True(await service.IsEnabledAsync(ModuleNames.Finance));
        }

        private static TenantModuleService Service(TestHost host, bool enforce) => new(
            host.Context,
            host.TenantAccessor,
            new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new ModuleSettings { Enforce = enforce }));

        private static ModuleBehavior<GatedRequest, Unit> Behavior(TenantModuleService service) => new(service);

        [RequiresModule(ModuleNames.Finance)]
        private record MarkedRequest : IRequest<Unit>;

        [RequiresModule(ModuleNames.Finance)]
        private record GatedRequest : IRequest<Unit>;

        [RequiresModule(null)]
        private record OpenRequest : IRequest<Unit>;
    }
}
