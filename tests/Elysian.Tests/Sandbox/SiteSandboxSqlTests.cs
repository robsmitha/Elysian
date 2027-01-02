using System.Text.RegularExpressions;
using Elysian.Application.Features.Platform;
using Elysian.Application.Features.Sandbox;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Identity;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Samples;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Elysian.Tests.Sandbox
{
    /// <summary>
    /// The whole copy against a real SQL Server, with row-level security in force: a row in every table that is
    /// copied, started over twice, and the real site the same to the last character afterwards
    /// </summary>
    public sealed class SiteSandboxSqlTests : IDisposable
    {
        private static readonly ElysianTenantInfo Site = new()
        {
            Id = "tenant-real", Identifier = "jane", Name = "Jane", Platform = PlatformNames.Photography, Runtime = RuntimeNames.Cloud, Status = TenantStatusNames.Active,
            TemplateKey = "classic", TemplateVersion = 1, ContentVersion = 1,
        };
        private static readonly ElysianTenantInfo Sandbox = Site with { Id = "tenant-copy", Identifier = "jane-sandbox", SandboxOf = Site.Id, SandboxState = SandboxStates.Copying, ContentVersion = null };

        private readonly SqlTestDatabase? database;
        private readonly List<PlatformContext> platforms = [];
        private readonly List<Guid> realIds = [];
        private readonly List<string> copiedFiles = [];
        private int sessionId;

        public SiteSandboxSqlTests()
        {
            if (!SqlTestDatabase.Available) return;
            database = new SqlTestDatabase("Sandbox");
            var platform = Platform();
            platform.Tenants.AddRange(Site with { }, Sandbox with { });
            foreach (var tenant in new[] { Site, Sandbox })
            {
                platform.Merchants.Add(PlatformContext.Stamp(new Merchant { MerchantIdentifier = tenant.Identifier!, Name = "Jane", Description = "Jane", WebsiteUrl = "", MerchantTypeId = 1 }, "seed", DateTimeOffset.UtcNow));
            }
            platform.SaveChanges();
            Seed(platform.Merchants.Single(m => m.MerchantIdentifier == "jane").MerchantId);
        }

        public void Dispose()
        {
            platforms.ForEach(p => p.Dispose());
            database?.Dispose();
        }

        private PlatformContext Platform()
        {
            var platform = new PlatformContext(new DbContextOptionsBuilder<PlatformContext>().UseSqlServer(database!.ConnectionString)
                .AddInterceptors(new TenantSessionContextInterceptor(bypass: true)).Options);
            platforms.Add(platform);
            return platform;
        }

        /// <summary>A row in every copied table, made from the model: whatever is added to the list later is seeded and checked too</summary>
        private void Seed(int merchantId)
        {
            using var context = database!.Context(Site);
            var keys = new Dictionary<Type, object>();
            foreach (var clr in SandboxTables.Copied)
            {
                var type = context.Model.FindEntityType(clr)!;
                var row = Activator.CreateInstance(clr)!;
                foreach (var property in type.GetProperties().Where(p => p.PropertyInfo != null))
                {
                    var principal = property.GetContainingForeignKeys().Select(k => k.PrincipalEntityType.ClrType).FirstOrDefault(t => t != clr);
                    object? value = property.PropertyInfo!.GetValue(row);
                    if (property.Name == "TenantId") value = Site.Id;
                    else if (principal != null && keys.TryGetValue(principal, out var key)) value = key;
                    else if (principal != null) value = property.Name == "MerchantId" ? merchantId : property.IsNullable ? null : 1;
                    else if (property.IsPrimaryKey() && property.ClrType == typeof(Guid)) value = Guid.NewGuid();
                    // Some point at another row by name only, with no foreign key to say so
                    else if (property.ClrType == typeof(Guid) && keys.FirstOrDefault(k => k.Key.Name + "Id" == property.Name).Value is { } named) value = named;
                    else if (property.ClrType == typeof(string) && !property.IsPrimaryKey())
                    {
                        // A file's path and an id, wherever there is room for them
                        var photo = (Guid)(keys.GetValueOrDefault(typeof(Photo)) ?? Guid.NewGuid());
                        value = property.Name.EndsWith("Json", StringComparison.Ordinal) ? "{}"
                            : property.GetMaxLength() is { } most && most < 200 ? "t" : $"photos/jane/{photo}/v1/480.webp and jane/{photo:N}/a.jpg";
                    }
                    property.PropertyInfo.SetValue(row, value);
                }
                Real(row);
                context.Add(row);
                context.SaveChanges();
                keys[clr] = type.FindPrimaryKey()!.Properties.Single().PropertyInfo!.GetValue(row)!;
                if (keys[clr] is Guid id) realIds.Add(id);
            }
            sessionId = (int)keys[typeof(Product)];

            // The story's cover is a photo of the story: each points at the other
            var story = context.Stories.Single();
            if (context.Model.FindEntityType(typeof(Story))!.GetForeignKeys().FirstOrDefault(k => k.PrincipalEntityType.ClrType == typeof(Photo)) is { } cover)
            {
                cover.Properties.Single().PropertyInfo!.SetValue(story, keys[typeof(Photo)]);
            }
            context.TenantSettings.Single().Json = $$"""{"SessionHours":{"{{sessionId}}":[{"Day":1}]},"PaymentsPreviewKeyHash":"secret-hash","FromEmailAddress":"jane@example.com"}""";
            // Never copied: a client
            context.StudioContacts.Add(new StudioContact { ContactId = Guid.NewGuid(), TenantId = Site.Id!, Name = "A real client", Email = "client@example.com", Status = "client", Source = "manual" });
            context.SaveChanges();
        }

        private static void Real(object row)
        {
            switch (row)
            {
                case Photo photo: (photo.Status, photo.Version) = (PhotoStatus.Ready, 1); break;
                case SiteContentVersion version: (version.Version, version.TemplateKey, version.TemplateVersion) = (1, "classic", 1); break;
                case SiteContentDraft draft: draft.TemplateKey = "classic"; break;
                case TenantSetting setting: setting.Section = BookingSettings.SectionName; break;
                case ShopDiscount discount: discount.Uses = 7; break;
                case StayProperty property:
                    (property.DoorCode, property.WifiName, property.WifiPassword, property.FeedKey) = ("4471", "HouseNet", "hunter2", "feed-key");
                    property.TimeZone = "America/New_York";
                    break;
            }
        }

        private async Task<string> RunAsync()
        {
            var tenant = (await Platform().Tenants.AsNoTracking().SingleAsync(t => t.Id == Sandbox.Id)) with { };
            var accessor = SqlTestDatabase.Accessor(tenant);
            var context = database!.Context(tenant);
            var platform = Platform();
            var photos = new Mock<IPhotoStorage>();
            photos.Setup(p => p.CopyFolderAsync("jane/", "jane-sandbox/", It.IsAny<Func<string, string>>(), It.IsAny<CancellationToken>()))
                .Callback((string _, string _, Func<string, string> rename, CancellationToken _) => copiedFiles.Add(rename($"jane/{context.Photos.AsNoTracking().Count()}/{realIds[1]}/a.jpg")))
                .ReturnsAsync(1);
            var options = new DbContextOptionsBuilder<ElysianContext>().UseSqlServer(database.ConnectionString)
                .AddInterceptors(new TenantSessionContextInterceptor(false), new AuditableEntityInterceptor(new ClaimsPrincipalAccessor(), TimeProvider.System)).Options;
            var edge = new Mock<ISiteContentEdge> { CallBase = true };
            return await new CopySiteToSandboxCommandHandler(context, platform, options, new SqlTenantDataEraser(platform, NullLogger<SqlTenantDataEraser>.Instance), accessor,
                TimeProvider.System, NullLogger<CopySiteToSandboxCommandHandler>.Instance,
                new SiteExtrasPublisher(context, platform, edge.Object, accessor, NullLogger<SiteExtrasPublisher>.Instance, SampleContentTests.Templates), photos.Object)
                .Handle(new CopySiteToSandboxCommand(), default);
        }

        private async Task AskAsync()
        {
            var platform = Platform();
            (await platform.Tenants.SingleAsync(t => t.Id == Sandbox.Id)).SandboxState = SandboxStates.Copying;
            await platform.SaveChangesAsync();
        }

        /// <summary>Every row a tenant has, as text, by table</summary>
        private Dictionary<string, string> Dump(ElysianTenantInfo tenant)
        {
            using var connection = new SqlConnection(database!.ConnectionString);
            connection.Open();
            using (var bypass = connection.CreateCommand())
            {
                bypass.CommandText = $"EXEC sp_set_session_context @key = N'{RowLevelSecurity.BypassKey}', @value = 1";
                bypass.ExecuteNonQuery();
            }
            return RowLevelSecurity.ProtectedTables.ToDictionary(t => t, table =>
            {
                using var command = connection.CreateCommand();
                command.CommandText = $"SELECT ISNULL((SELECT * FROM [{table}] WHERE [TenantId] = @id ORDER BY 1 FOR JSON PATH), '')";
                command.Parameters.AddWithValue("@id", tenant.Id);
                return (string)command.ExecuteScalar()!;
            });
        }

        [Fact]
        public async Task The_site_is_copied_whole_twice_and_is_itself_untouched()
        {
            if (!SqlTestDatabase.Available) return;
            var before = Dump(Site);

            await RunAsync();
            var first = Dump(Sandbox);

            // Somebody uses it, and then starts over
            using (var context = database!.Context(Sandbox))
            {
                context.StudioContacts.Add(new StudioContact { ContactId = Guid.NewGuid(), TenantId = Sandbox.Id!, Name = "Pretend", Email = "p@example.com", Status = "client", Source = "manual" });
                context.PaymentAccounts.Add(new PaymentAccount { StripeAccountId = "acct_own", IsLive = false });
                await context.SaveChangesAsync();
            }
            await AskAsync();
            await RunAsync();
            var second = Dump(Sandbox);

            Assert.Equal(before, Dump(Site));
            using var model = database.Context(Sandbox);
            foreach (var type in SandboxTables.Copied)
            {
                var table = model.Model.FindEntityType(type)!.GetTableName()!;
                Assert.True(before[table].Length > 0, $"The test has no {table} to copy");
                Assert.True(first[table].Length > 0, $"{table} wasn't copied");
                Assert.True(second[table].Length > 0, $"{table} wasn't copied the second time");
            }
            foreach (var table in SandboxTables.StartsEmpty.Concat(SandboxTables.Never).Concat(SandboxTables.NotForSites))
            {
                Assert.True(second[table].Length == 0, $"{table} should be empty in a sandbox that was started over");
            }
            Assert.Contains("acct_own", second["PaymentAccount"]);

            // Nothing in it points back at the real site: not an id, and not a file
            var all = string.Concat(second.Values);
            foreach (var id in realIds)
            {
                Assert.DoesNotContain(id.ToString(), all, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(id.ToString("N"), all, StringComparison.OrdinalIgnoreCase);
            }
            Assert.DoesNotMatch(new Regex(@"(?<![\w-])jane(/|\\/)"), all);
            Assert.DoesNotContain("tenant-real", all);

            // And nothing that would let a stranger in, or that is the site's own business
            foreach (var secret in new[] { "4471", "HouseNet", "hunter2", "feed-key", "secret-hash", "jane@example.com", "A real client" })
            {
                Assert.DoesNotContain(secret, all);
            }
        }

        [Fact]
        public async Task What_rows_point_at_is_kept_and_what_was_used_up_starts_again()
        {
            if (!SqlTestDatabase.Available) return;
            await RunAsync();

            using var copy = database!.Context(Sandbox);
            var product = await copy.Products.SingleAsync();
            Assert.NotEqual(sessionId, product.ProductId);
            Assert.Equal(product.ProductId, (await copy.ProductSessions.SingleAsync()).ProductId);
            Assert.Contains($"\"{product.ProductId}\"", (await copy.TenantSettings.SingleAsync()).Json);
            Assert.Equal(Platform().Merchants.Single(m => m.MerchantIdentifier == "jane-sandbox").MerchantId, product.MerchantId);
            Assert.Equal(0, (await copy.ShopDiscounts.SingleAsync()).Uses);
            Assert.Equal((await copy.Stories.SingleAsync()).StoryId, (await copy.Photos.SingleAsync()).StoryId);
            Assert.StartsWith("jane-sandbox/", Assert.Single(copiedFiles));

            var row = await Platform().Tenants.SingleAsync(t => t.Id == Sandbox.Id);
            Assert.Equal(SandboxStates.Ready, row.SandboxState);
            Assert.NotNull(row.SandboxCopiedAt);
            Assert.Equal((await copy.SiteContentVersions.ToListAsync()).Max(v => v.Version), row.ContentVersion);
        }

        [Fact]
        public async Task A_published_number_is_never_used_again()
        {
            if (!SqlTestDatabase.Available) return;
            await RunAsync();
            var first = (await Platform().Tenants.SingleAsync(t => t.Id == Sandbox.Id)).ContentVersion;
            await AskAsync();
            await RunAsync();
            Assert.True((await Platform().Tenants.SingleAsync(t => t.Id == Sandbox.Id)).ContentVersion > first);
        }

        [Fact]
        public async Task A_real_site_cant_be_emptied_or_copied_over()
        {
            if (!SqlTestDatabase.Available) return;
            var before = Dump(Site);
            var platform = Platform();
            var eraser = new SqlTenantDataEraser(platform, NullLogger<SqlTenantDataEraser>.Instance);

            await Assert.ThrowsAsync<InvalidOperationException>(() => eraser.EmptySandboxAsync(Site.Id!, SandboxTables.Emptied));
            // And the statement itself refuses, had anything got that far
            foreach (var table in SandboxTables.Emptied)
            {
                Assert.Equal(0, await platform.Database.ExecuteSqlRawAsync(SqlTenantDataEraser.SandboxStatement(table), new SqlParameter("@id", Site.Id)));
            }
            var context = database!.Context(Site);
            await Assert.ThrowsAsync<InvalidOperationException>(() => SandboxCopier.CopyAsync(context, context, Site, Site, 1, 1, default));
            Assert.Equal(before, Dump(Site));
        }

        [Fact]
        public async Task Erasing_a_deleted_site_removes_a_story_and_the_photo_on_its_cover()
        {
            if (!SqlTestDatabase.Available) return;
            await RunAsync();
            var copy = Dump(Sandbox);

            await new SqlTenantDataEraser(Platform(), NullLogger<SqlTenantDataEraser>.Instance).EraseAsync(Site.Id!, Site.Identifier!);

            Assert.All(Dump(Site), t => Assert.Equal("", t.Value));
            Assert.Equal(copy, Dump(Sandbox));
        }

        [Fact]
        public async Task A_site_can_only_ever_have_one()
        {
            if (!SqlTestDatabase.Available) return;
            var platform = Platform();
            platform.Tenants.Add(Sandbox with { Id = "another", Identifier = "another-sandbox" });
            await Assert.ThrowsAsync<DbUpdateException>(() => platform.SaveChangesAsync());
        }
    }
}
