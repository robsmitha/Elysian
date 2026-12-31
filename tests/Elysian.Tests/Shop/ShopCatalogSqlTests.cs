using Elysian.Application.Exceptions;
using Elysian.Application.Features.Shop;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace Elysian.Tests.Shop
{
    /// <summary>
    /// A shop's catalogue against a real SQL Server: the database's own policy keeps one site's headings,
    /// items, combinations and photo links from another, below the application's filter, and a connection that
    /// declared no site sees none. Without ELYSIAN_TEST_SQL these pass without doing anything.
    /// </summary>
    public sealed class ShopCatalogSqlTests : IDisposable
    {
        private static readonly ElysianTenantInfo TenantA = new() { Id = "tenant-a", Identifier = "a", Name = "A", Platform = PlatformNames.Shop, Runtime = RuntimeNames.Cloud };
        private static readonly ElysianTenantInfo TenantB = TenantA with { Id = "tenant-b", Identifier = "b", Name = "B" };
        private static readonly string[] Tables = ["ShopCategory", "ShopItem", "ShopVariant", "ShopItemPhoto"];

        private readonly SqlTestDatabase sql = new("ShopCatalogTest");

        public void Dispose() => sql.Dispose();

        private static IPhotoStorage Storage()
        {
            var storage = new Mock<IPhotoStorage>();
            storage.Setup(s => s.GetPublicUrl(It.IsAny<string>())).Returns<string>(path => "https://img.example.com/" + path);
            return storage.Object;
        }

        private (ElysianContext Context, ShopCatalogReader Reader) As(ElysianTenantInfo tenant)
        {
            var context = sql.Context(tenant);
            return (context, new ShopCatalogReader(context, Storage(), SqlTestDatabase.Accessor(tenant)));
        }

        /// <summary>An item with two sizes, a heading and a photo: a row in each of the four tables</summary>
        private async Task<ShopItemModel> Add(ElysianTenantInfo tenant, string name)
        {
            var (context, reader) = As(tenant);
            var heading = (await new SaveShopCategoryCommandHandler(context, reader).Handle(new SaveShopCategoryCommand(null, $"{name}s", null, null), default))
                .Categories.Last(c => c.Name == $"{name}s");
            var item = await new CreateShopItemCommandHandler(context, reader).Handle(new CreateShopItemCommand(name, heading.Id, 800), default);
            await new SaveShopItemOptionsCommandHandler(context, reader)
                .Handle(new SaveShopItemOptionsCommand(item.Id, [new(null, "Size", [new(null, "Small"), new(null, "Large")])]), default);
            var photo = new Photo { PhotoId = Guid.NewGuid(), Category = ShopCatalogs.PhotoCategory, Status = PhotoStatus.Ready, Version = 1, Width = 1200, Height = 800,
                VariantWidths = [480, 960], OriginalBlobName = "o", OriginalFileName = "a.jpg" };
            context.Photos.Add(photo);
            await context.SaveChangesAsync();
            return await new SetShopItemPhotosCommandHandler(context, reader).Handle(new SetShopItemPhotosCommand(item.Id, [photo.PhotoId]), default);
        }

        [Fact]
        public async Task One_sites_catalogue_is_invisible_to_another_and_to_a_connection_that_names_no_site()
        {
            if (!SqlTestDatabase.Available) return;

            var mine = await Add(TenantA, "Loaf");
            await Add(TenantA, "Roll");
            var theirs = await Add(TenantB, "Loaf");

            // The same name gives the same address on two sites: a slug is unique within a site only
            Assert.Equal(mine.Slug, theirs.Slug);

            // Through the application, each site reads its own
            var (a, readerA) = As(TenantA);
            var (b, readerB) = As(TenantB);
            Assert.Equal(["Loaf", "Roll"], (await readerA.CatalogAsync(null, default)).Items.Select(i => i.Name));
            Assert.Equal(["Loaf"], (await readerB.CatalogAsync(null, default)).Items.Select(i => i.Name));
            await Assert.ThrowsAsync<NotFoundException>(() => new GetShopItemQueryHandler(b, readerB).Handle(new GetShopItemQuery(mine.Id), default));

            // Below the application's filter, the database says the same, for every table of the catalogue.
            // (Combinations: the one a new item starts with, marked gone, and its two sizes.)
            var expected = new Dictionary<string, int> { ["ShopCategory"] = 1, ["ShopItem"] = 1, ["ShopVariant"] = 3, ["ShopItemPhoto"] = 1 };
            foreach (var table in Tables)
            {
                Assert.Equal(2 * expected[table], sql.Scalar($"SELECT COUNT(*) FROM [{table}]", "tenant-a"));
                Assert.Equal(expected[table], sql.Scalar($"SELECT COUNT(*) FROM [{table}]", "tenant-b"));
                // Strict: with no site declared there is nothing to see
                Assert.Equal(0, sql.Scalar($"SELECT COUNT(*) FROM [{table}]", null));
            }
            Assert.Equal(2, await a.ShopItems.IgnoreQueryFilters().CountAsync());
            Assert.Equal(1, await b.ShopItems.IgnoreQueryFilters().CountAsync());
            Assert.Equal(0, await sql.Context(new ElysianTenantInfo()).ShopItems.IgnoreQueryFilters().CountAsync());

            // One site cannot change or remove another's rows by their ids, in plain SQL, as itself
            var variant = mine.Variants[0].Id;
            Assert.Equal(0, sql.Scalar($"UPDATE [ShopItem] SET [PriceCents] = 1 WHERE [ShopItemId] = '{mine.Id}'; SELECT @@ROWCOUNT", "tenant-b"));
            Assert.Equal(0, sql.Scalar($"UPDATE [ShopVariant] SET [PriceCents] = 1 WHERE [ShopVariantId] = '{variant}'; SELECT @@ROWCOUNT", "tenant-b"));
            Assert.Equal(0, sql.Scalar($"DELETE FROM [ShopItemPhoto] WHERE [ShopItemId] = '{mine.Id}'; SELECT @@ROWCOUNT", "tenant-b"));
            Assert.Equal(0, sql.Scalar($"DELETE FROM [ShopCategory] WHERE [ShopCategoryId] = '{mine.CategoryId}'; SELECT @@ROWCOUNT", "tenant-b"));
            // Nor write a row that claims to be the other's (one with an address of its own, so only the policy can refuse it)
            var elsewhere = await Add(TenantB, "Elsewhere");
            var refused = Assert.Throws<SqlException>(() => sql.Scalar(
                $"UPDATE [ShopItem] SET [TenantId] = N'tenant-a' WHERE [ShopItemId] = '{elsewhere.Id}'; SELECT @@ROWCOUNT", "tenant-b"));
            Assert.Contains("block predicate", refused.Message, StringComparison.OrdinalIgnoreCase);
            refused = Assert.Throws<SqlException>(() => sql.Scalar(
                $"INSERT INTO [ShopItemPhoto] ([ShopItemPhotoId], [TenantId], [ShopItemId], [PhotoId], [SortOrder]) VALUES (NEWID(), N'tenant-a', '{elsewhere.Id}', NEWID(), 0); SELECT @@ROWCOUNT",
                "tenant-b"));
            Assert.Contains("block predicate", refused.Message, StringComparison.OrdinalIgnoreCase);

            var still = await new GetShopItemQueryHandler(a, readerA).Handle(new GetShopItemQuery(mine.Id), default);
            Assert.Equal((800L, 2, 1), (still.PriceCents, still.Variants.Count, still.Photos.Count));
            Assert.All(still.Variants, v => Assert.Null(v.PriceCents));
        }

        [Fact]
        public async Task Items_deleted_together_come_back_on_their_own_site_and_nobody_can_bring_back_anothers()
        {
            if (!SqlTestDatabase.Available) return;

            var (loaf, roll) = (await Add(TenantA, "Loaf"), await Add(TenantA, "Roll"));
            var (a, readerA) = As(TenantA);
            var done = await new BulkShopItemsCommandHandler(a, readerA).Handle(new BulkShopItemsCommand([loaf.Id, roll.Id], ShopBulkActions.Delete), default);
            Assert.Equal((2, 0), (done.Changed, done.Catalog!.Items.Count));

            // Another site that somehow had the list finds nothing to bring back
            var (b, readerB) = As(TenantB);
            var refused = await new UndoShopItemsCommandHandler(b, readerB).Handle(new UndoShopItemsCommand(done.Undo), default);
            Assert.Equal((0, 2), (refused.Changed, refused.Skipped.Count));

            // As the page sends it back: through JSON, and from another connection, the moment it was changed still matches
            var sent = System.Text.Json.JsonSerializer.Deserialize<List<ShopItemWas>>(System.Text.Json.JsonSerializer.Serialize(done.Undo));
            (a, readerA) = As(TenantA);
            var undone = await new UndoShopItemsCommandHandler(a, readerA).Handle(new UndoShopItemsCommand(sent), default);
            Assert.Equal((2, 0), (undone.Changed, undone.Skipped.Count));
            var back = await new GetShopItemQueryHandler(a, readerA).Handle(new GetShopItemQuery(loaf.Id), default);
            // Its two sizes, and not the one it was bought in before it had any
            Assert.Equal((loaf.Slug, 2, 1), (back.Slug, back.Variants.Count, back.Photos.Count));
        }

        [Fact]
        public async Task The_indexes_hold_what_the_handlers_check()
        {
            if (!SqlTestDatabase.Available) return;

            var first = await Add(TenantA, "Loaf");
            var second = await Add(TenantA, "Loaf");
            Assert.NotEqual(first.Slug, second.Slug);

            // Two items of one site cannot share an address
            var context = sql.Context(TenantA);
            var row = await context.ShopItems.SingleAsync(i => i.ShopItemId == second.Id);
            row.Slug = first.Slug;
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

            // Nor an item hold the same combination twice
            context = sql.Context(TenantA);
            context.ShopVariants.Add(new ShopVariant { ShopVariantId = Guid.NewGuid(), ShopItemId = first.Id, Key = first.Variants[0].Key });
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

            // Nor show the same photo twice
            context = sql.Context(TenantA);
            context.ShopItemPhotos.Add(new ShopItemPhoto { ShopItemPhotoId = Guid.NewGuid(), ShopItemId = first.Id, PhotoId = first.Photos[0].Id, SortOrder = 5 });
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

            // A removed item gives its address back, and its combinations and photo links go with it
            var (again, reader) = As(TenantA);
            await new DeleteShopItemCommandHandler(again, reader).Handle(new DeleteShopItemCommand(second.Id), default);
            var (fresh, freshReader) = As(TenantA);
            var third = await new CreateShopItemCommandHandler(fresh, freshReader).Handle(new CreateShopItemCommand("Loaf"), default);
            Assert.Equal(second.Slug, third.Slug);
            Assert.Equal(0, sql.Scalar($"SELECT COUNT(*) FROM [ShopItemPhoto] WHERE [ShopItemId] = '{second.Id}'", "tenant-a"));
            Assert.Equal(0, sql.Scalar($"SELECT COUNT(*) FROM [ShopVariant] WHERE [ShopItemId] = '{second.Id}' AND [IsDeleted] = 0", "tenant-a"));
        }
    }
}
