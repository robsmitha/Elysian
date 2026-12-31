using System.Text;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Shop;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Elysian.Tests.Shop
{
    /// <summary>
    /// An import against a real SQL Server: its three tables are one site's own, two workers with the same piece
    /// add nothing twice, a site runs one at a time, and stock is counted while an order may be taking some.
    /// Without ELYSIAN_TEST_SQL these pass without doing anything.
    /// </summary>
    public sealed class ShopImportSqlTests : IDisposable
    {
        private static readonly ElysianTenantInfo TenantA = new() { Id = "tenant-a", Identifier = "a", Name = "A", Platform = PlatformNames.Shop, Runtime = RuntimeNames.Cloud };
        private static readonly ElysianTenantInfo TenantB = TenantA with { Id = "tenant-b", Identifier = "b", Name = "B" };

        private readonly SqlTestDatabase sql = new("ShopImportTest");

        public void Dispose() => sql.Dispose();

        /// <summary>One request or one worker: everything with a connection of its own</summary>
        private sealed class Scope(SqlTestDatabase sql, ElysianTenantInfo tenant)
        {
            private static readonly byte[] Jpg = [0xFF, 0xD8, 0xFF, 1];
            public ElysianContext Context { get; } = sql.Context(tenant);
            private readonly IShopImportQueue queue = Mock.Of<IShopImportQueue>();

            private ShopCatalogReader Catalog => new(Context, Mock.Of<IPhotoStorage>(), SqlTestDatabase.Accessor(tenant));
            private ShopImportReader Reader => new(Context, Catalog, new ShopImportSources());

            public ShopImportRunner Runner()
            {
                var fetcher = new Mock<IShopPhotoFetcher>();
                fetcher.Setup(f => f.FetchAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ShopPhotoFetch(Jpg));
                return new(Context, Reader, Catalog, queue, SqlTestDatabase.Accessor(tenant), Mock.Of<IPhotoStorage>(), NullLogger<ShopImportRunner>.Instance, fetcher.Object);
            }

            public Task<ShopImportModel> Read(string csv) =>
                new ReadShopImportCommandHandler(Context, Reader, new ShopImportSources(), new ShopImportAssistance(Context)).Handle(new("items.csv", Encoding.UTF8.GetBytes(csv)), default);

            public Task<ShopImportModel> Save(Guid id, ShopImportOptions options) => new SaveShopImportCommandHandler(Context, Reader).Handle(new(id, null, options), default);

            public Task<ShopImportModel> Start(Guid id) => new StartShopImportCommandHandler(Context, Reader, queue, SqlTestDatabase.Accessor(tenant)).Handle(new(id), default);

            public Task<ShopImportModel> Get(Guid id) => new GetShopImportQueryHandler(Context, Reader, queue, SqlTestDatabase.Accessor(tenant)).Handle(new(id), default);

            public Task<ShopImportModel> Undo(Guid id) => new UndoShopImportCommandHandler(Context, Reader, Catalog, queue, SqlTestDatabase.Accessor(tenant)).Handle(new(id), default);
        }

        private Scope As(ElysianTenantInfo tenant) => new(sql, tenant);

        private async Task<ShopImportModel> RunAsync(ElysianTenantInfo tenant, Guid id)
        {
            for (var i = 0; i < 20 && ShopImportStatuses.Busy.Contains((await As(tenant).Get(id)).Status); i++)
            {
                await As(tenant).Runner().StepAsync(id, default);
            }
            return await As(tenant).Get(id);
        }

        private async Task<Guid> LocationAsync(ElysianTenantInfo tenant)
        {
            var context = sql.Context(tenant);
            var place = new BusinessLocation { BusinessLocationId = Guid.NewGuid(), Name = "Mill Street", Slug = "mill-street", TimeZone = "America/Chicago" };
            context.BusinessLocations.Add(place);
            await context.SaveChangesAsync();
            return place.BusinessLocationId;
        }

        [Fact]
        public async Task An_import_is_one_sites_own_in_every_table_from_start_to_undo()
        {
            if (!SqlTestDatabase.Available) return;

            await LocationAsync(TenantA);
            await LocationAsync(TenantB);
            const string file = "Name,Category,Price,Size,Qty,SKU,Photo\nTee,Clothes,20,S,5,T-S,https://a.example.com/t.jpg\nTee,,22,L,3,T-L,\nLoaf,Bread,8,,2,LOAF,https://a.example.com/l.jpg\n";
            var (mine, theirs) = ((await As(TenantA).Read(file)).Id, (await As(TenantB).Read(file)).Id);
            await As(TenantA).Start(mine);
            await As(TenantB).Start(theirs);
            await Assert.ThrowsAsync<NotFoundException>(() => As(TenantB).Get(mine));

            // The same address for a photo of two items is one photo
            var done = await RunAsync(TenantA, mine);
            Assert.Equal((ShopImportStatuses.Done, 2, 0, 2), (done.Status, done.Added, done.Failed, done.PhotosAdded));
            Assert.Equal(10, sql.Scalar("SELECT SUM([Available]) FROM [ShopStock]", "tenant-a"));
            // The history says where those numbers came from
            Assert.Equal(3, sql.Scalar("SELECT COUNT(*) FROM [ShopStockMove] WHERE [Reason] = N'imported'", "tenant-a"));

            foreach (var (table, rows) in new[] { ("ShopImport", 1), ("ShopImportRow", 3), ("ShopImportPhoto", 2) })
            {
                Assert.Equal(rows, sql.Scalar($"SELECT COUNT(*) FROM [{table}]", "tenant-a"));
                Assert.Equal(rows == 2 ? 0 : rows, sql.Scalar($"SELECT COUNT(*) FROM [{table}]", "tenant-b"));
                Assert.Equal(0, sql.Scalar($"SELECT COUNT(*) FROM [{table}]", null));
                Assert.Equal(0, sql.Scalar($"DELETE FROM [{table}] WHERE [ShopImportId] = '{mine}'; SELECT @@ROWCOUNT", "tenant-b"));
            }
            var refused = Assert.Throws<SqlException>(() => sql.Scalar($"UPDATE [ShopImport] SET [TenantId] = N'tenant-a' WHERE [ShopImportId] = '{theirs}'; SELECT @@ROWCOUNT", "tenant-b"));
            Assert.Contains("block predicate", refused.Message, StringComparison.OrdinalIgnoreCase);

            // Read back from the database, an item that nobody touched is still the one that was added
            var undone = await As(TenantA).Undo(mine);
            Assert.Empty(undone.Kept);
            Assert.Equal(0, sql.Scalar("SELECT COUNT(*) FROM [ShopItem] WHERE [IsDeleted] = 0", "tenant-a"));
            Assert.Equal(0, sql.Scalar("SELECT COUNT(*) FROM [Photo] WHERE [IsDeleted] = 0", "tenant-a"));
            await As(TenantA).Runner().StepAsync(mine, default);
            Assert.Equal(0, sql.Scalar("SELECT COUNT(*) FROM [ShopImportPhoto] WHERE [PhotoId] IS NOT NULL", "tenant-a"));
        }

        [Fact]
        public async Task Two_workers_with_the_same_piece_and_two_imports_at_once_do_the_work_once()
        {
            if (!SqlTestDatabase.Available) return;

            var id = (await As(TenantA).Read("Name,Price\n" + string.Concat(Enumerable.Range(1, 40).Select(i => $"Item {i},{i}\n")))).Id;
            // Started in two windows together
            var starts = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
            {
                try { return (await As(TenantA).Start(id)).Status; }
                catch (ConflictException) { return ShopImportStatuses.Running; }
            })));
            Assert.All(starts, s => Assert.Equal(ShopImportStatuses.Running, s));

            await Task.WhenAll(As(TenantA).Runner().StepAsync(id, default), As(TenantA).Runner().StepAsync(id, default));
            var other = (await As(TenantA).Read("Name,Price\nLoaf,8\n")).Id;
            await Assert.ThrowsAsync<ConflictException>(() => As(TenantA).Start(other));
            var refused = Assert.Throws<SqlException>(() => sql.Scalar($"UPDATE [ShopImport] SET [Status] = N'running' WHERE [ShopImportId] = '{other}'; SELECT 1", "tenant-a"));
            Assert.Contains(ShopImport.BusyIndex, refused.Message);

            var done = await RunAsync(TenantA, id);
            Assert.Equal((ShopImportStatuses.Done, 40, 0), (done.Status, done.Added, done.Failed));
            Assert.Equal(40, sql.Scalar("SELECT COUNT(*) FROM [ShopItem]", "tenant-a"));
            Assert.Equal(40, sql.Scalar("SELECT COUNT(DISTINCT [Name]) FROM [ShopItem]", "tenant-a"));
        }

        [Fact]
        public async Task A_recount_and_an_order_at_the_same_moment_are_both_kept()
        {
            if (!SqlTestDatabase.Available) return;

            await LocationAsync(TenantA);
            const string file = "Name,Price,SKU,Qty\nLoaf,8,LOAF,10\n";
            var first = (await As(TenantA).Read(file)).Id;
            await As(TenantA).Start(first);
            await RunAsync(TenantA, first);

            var again = (await As(TenantA).Read(file.Replace(",10", ",50"))).Id;
            await As(TenantA).Save(again, new ShopImportOptions(ShopImportDuplicates.Update, Stock: true));
            await As(TenantA).Start(again);
            await Task.WhenAll(As(TenantA).Runner().StepAsync(again, default),
                Task.Run(() => sql.Scalar("UPDATE [ShopStock] SET [SetAside] = [SetAside] + 1; SELECT 1", "tenant-a")));
            Assert.Equal((50, 1), (sql.Scalar("SELECT [Available] FROM [ShopStock]", "tenant-a"), sql.Scalar("SELECT [SetAside] FROM [ShopStock]", "tenant-a")));
            Assert.Equal(2, sql.Scalar("SELECT COUNT(*) FROM [ShopStockMove]", "tenant-a"));
            Assert.Equal((ShopImportStatuses.Done, 1), ((await RunAsync(TenantA, again)).Status, (await As(TenantA).Get(again)).Updated));
        }
    }
}
