using System.Collections.Concurrent;
using System.Data.Common;
using Elysian.Application.Exceptions;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Identity;
using Finbuckle.MultiTenant;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// Who is listed what, against a real SQL Server: the two helpers translated to SQL, the ZIP's audience
    /// column and its default, how many statements a guest's photo list costs, and another site with this
    /// site's ids and tokens. Set ELYSIAN_TEST_SQL to a server-level connection string (no database), as for
    /// ClientGalleryDeliverySqlTests; each run creates and drops its own database. Without the variable these
    /// tests pass without doing anything.
    /// </summary>
    public sealed class ClientGalleryAudienceSqlTests : IDisposable
    {
        private static readonly string? Server = Environment.GetEnvironmentVariable("ELYSIAN_TEST_SQL");

        private static readonly ElysianTenantInfo TenantA = new() { Id = "tenant-a", Identifier = "a", Name = "A" };
        private static readonly ElysianTenantInfo TenantB = new() { Id = "tenant-b", Identifier = "b", Name = "B" };

        private readonly string database = $"Elysian_AudienceTest_{Guid.NewGuid():N}";
        private readonly ConcurrentBag<ElysianContext> contexts = [];
        private readonly GalleryWorld world = new();

        private string ConnectionString => new SqlConnectionStringBuilder(Server) { InitialCatalog = database }.ConnectionString;

        public ClientGalleryAudienceSqlTests()
        {
            if (Server == null)
            {
                return;
            }

            using var migrator = Context(new ElysianTenantInfo(), bypass: true);
            migrator.Database.Migrate();
        }

        public void Dispose()
        {
            foreach (var context in contexts)
            {
                context.Dispose();
            }
            if (Server == null)
            {
                return;
            }

            SqlConnection.ClearAllPools();
            using var connection = new SqlConnection(Server);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"IF DB_ID(N'{database}') IS NOT NULL BEGIN ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]; END";
            command.ExecuteNonQuery();
        }

        private sealed class FixedTenantAccessor(ElysianTenantInfo tenant) : IMultiTenantContextAccessor<ElysianTenantInfo>, IMultiTenantContextAccessor
        {
            public IMultiTenantContext<ElysianTenantInfo> MultiTenantContext { get; } = new MultiTenantContext<ElysianTenantInfo> { TenantInfo = tenant };

            IMultiTenantContext IMultiTenantContextAccessor.MultiTenantContext => (IMultiTenantContext)MultiTenantContext;
        }

        private sealed class Statements : DbCommandInterceptor
        {
            public List<string> Sent { get; } = [];

            public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
                InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
            {
                Sent.Add(command.CommandText);
                return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
            }

            public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
                CancellationToken cancellationToken = default)
            {
                Sent.Add(command.CommandText);
                return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
            }
        }

        private ElysianContext Context(ElysianTenantInfo tenant, bool bypass = false, Statements? statements = null)
        {
            var builder = new DbContextOptionsBuilder<ElysianContext>()
                .UseSqlServer(ConnectionString)
                .AddInterceptors(new TenantSessionContextInterceptor(bypass), new AuditableEntityInterceptor(new ClaimsPrincipalAccessor(), world.Clock));
            if (statements != null)
            {
                builder.AddInterceptors(statements);
            }
            var context = new ElysianContext(new FixedTenantAccessor(tenant), builder.Options);
            contexts.Add(context);
            return context;
        }

        /// <summary>A request of its own: a new context, as each request has</summary>
        private GalleryKit Kit(ElysianTenantInfo tenant, Statements? statements = null) => new(Context(tenant, statements: statements), new FixedTenantAccessor(tenant), world);

        /// <summary>A public set with a photo for everyone and one for contacts; a set for contacts with one photo; a hidden set with one</summary>
        private async Task<(Guid GalleryId, string Slug, Guid ContactId, Guid Everyone, Guid Contacts, Guid InContactSet, Guid InHiddenSet, Guid ContactSet)> Arrange(
            ElysianTenantInfo tenant)
        {
            var (gallery, everyone) = await Kit(tenant).Published(d => d with { RequirePin = false, Pin = null });
            var contacts = await Kit(tenant).AddReadyPhoto(gallery.Id, gallery.Sets[0].Id, "contacts.jpg");
            var contactSet = (await Kit(tenant).AddSet(gallery.Id, "For the two of you")).Id;
            await Kit(tenant).UpdateSet(gallery.Id, contactSet, "For the two of you", visibility: "clientonly");
            var inContactSet = await Kit(tenant).AddReadyPhoto(gallery.Id, contactSet, "in-contact-set.jpg");
            var hiddenSet = (await Kit(tenant).AddSet(gallery.Id, "Outtakes")).Id;
            await Kit(tenant).UpdateSet(gallery.Id, hiddenSet, "Outtakes", visibility: "hidden");
            var inHiddenSet = await Kit(tenant).AddReadyPhoto(gallery.Id, hiddenSet, "in-hidden-set.jpg");
            Assert.Equal(1, (await Kit(tenant).MediaVisibility(gallery.Id, "contacts", contacts.MediaId)).Changed);
            var contact = await Kit(tenant).AddContact(gallery.Id, "Jo", "jo@example.com");
            await Kit(tenant).SetFavorites(gallery.Id);
            return (gallery.Id, gallery.Slug, contact.Id, everyone.MediaId, contacts.MediaId, inContactSet.MediaId, inHiddenSet.MediaId, contactSet);
        }

        private async Task<string> Contact(ElysianTenantInfo tenant, string slug)
        {
            var me = (await Kit(tenant).Register(slug, "jo@example.com", "Jo")).Token!;
            await Kit(tenant).ContactCode(slug, "jo@example.com", me);
            return (await Kit(tenant).ContactVerify(slug, "jo@example.com", world.Email.LastCode, me)).Token!;
        }

        [Fact]
        public async Task Who_is_listed_what_holds_on_a_real_database()
        {
            if (Server == null) return;

            var g = await Arrange(TenantA);
            var guest = (await Kit(TenantA).Register(g.Slug, "sam@example.com", "Sam")).Token!;
            var contact = await Contact(TenantA, g.Slug);
            var typed = (await Kit(TenantA).Register(g.Slug, "jo@example.com", "Not Jo")).Token!;
            Guid[] all = [g.Everyone, g.Contacts, g.InContactSet, g.InHiddenSet];
            Guid[] toContact = [g.Everyone, g.Contacts, g.InContactSet];

            foreach (var (token, listed) in new[] { (guest, new[] { g.Everyone }), (typed, new[] { g.Everyone }), (contact, toContact) })
            {
                var list = (await Kit(TenantA).Media(g.Slug, token)).List!;
                Assert.Equal(listed, list.Media.Select(m => m.Id));
                Assert.Equal(listed.Length > 1 ? 2 : 1, list.Sets.Count);

                foreach (var photo in all)
                {
                    if (listed.Contains(photo))
                    {
                        Assert.NotNull((await Kit(TenantA).Download(g.Slug, photo, token: token)).Link);
                    }
                    else
                    {
                        await Assert.ThrowsAsync<NotFoundException>(() => Kit(TenantA).Download(g.Slug, photo, token: token));
                        await Assert.ThrowsAsync<NotFoundException>(() => Kit(TenantA).Comment(g.Slug, token, photo, "Hello"));
                    }
                }

                var archive = (await Kit(TenantA).Archive(g.Slug, "gallery", token: token)).Archive!;
                var manifest = Application.Features.ClientGalleries.ClientGalleryZipManifest.FromBytes(
                    world.Storage.Archives[Application.Features.ClientGalleries.ClientGalleryPaths.ArchiveManifest("a", g.GalleryId, archive.ArchiveId)].Content);
                Assert.Equal(listed.Order(), manifest.Parts.SelectMany(p => p.Files).Select(f => f.MediaId).Order());
            }

            // The contact hearts everything; the guest on their row sees one, and so does the count
            Assert.Equal(3, (await Kit(TenantA).Favorite(g.Slug, contact, add: all)).List!.Count);
            var seen = (await Kit(TenantA).Favorites(g.Slug, typed)).Favorites!.Lists.Single();
            Assert.Equal([g.Everyone], seen.Photos!);
            Assert.Equal(1, seen.Count);
            Assert.Equal([g.Contacts, g.InContactSet, g.InHiddenSet], (await Kit(TenantA).Favorite(g.Slug, typed, add: all)).Skipped!);

            // Two ZIPs of the gallery, one per audience, each with its own audience in its row
            var audiences = Kit(TenantA).Context.ClientGalleryArchives.Where(a => a.Scope == "gallery").Select(a => a.Audience).ToList();
            Assert.Equal(["contact", "guest"], audiences.Order());
        }

        [Fact]
        public async Task A_ZIP_made_before_audiences_reads_as_a_guests()
        {
            if (Server == null) return;

            var column = Kit(TenantA).Context.Database.SqlQueryRaw<string>(
                "SELECT COLUMN_DEFAULT AS [Value] FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'ClientGalleryArchive' AND COLUMN_NAME = 'Audience'").ToList();
            Assert.Equal(["(N'guest')"], column);

            var g = await Arrange(TenantA);
            var guest = (await Kit(TenantA).Register(g.Slug, "sam@example.com", "Sam")).Token!;
            var archive = (await Kit(TenantA).Archive(g.Slug, "gallery", token: guest)).Archive!;

            // As a row written before the column existed: the default fills it
            Assert.Equal(1, await Kit(TenantA).Context.Database.ExecuteSqlRawAsync(
                "UPDATE [ClientGalleryArchive] SET [Audience] = DEFAULT WHERE [ArchiveId] = {0}", archive.ArchiveId));
            Assert.Equal("guest", Kit(TenantA).Context.ClientGalleryArchives.Single().Audience);
            Assert.NotNull((await Kit(TenantA).ArchiveStatus(g.Slug, archive.ArchiveId, guest)).Archive);
        }

        [Fact]
        public async Task A_guests_photo_list_asks_nothing_of_the_contact_list()
        {
            if (Server == null) return;

            var g = await Arrange(TenantA);
            var guest = (await Kit(TenantA).Register(g.Slug, "sam@example.com", "Sam")).Token!;
            var contact = await Contact(TenantA, g.Slug);

            foreach (var token in new string?[] { null, guest })
            {
                var statements = new Statements();
                await Kit(TenantA, statements).Media(g.Slug, token);
                Assert.DoesNotContain(statements.Sent, s => s.Contains("[ClientGalleryContact]") || s.Contains("[ClientGalleryVisitor]"));
            }

            // A contact's costs one more: their row and the list, together
            var asked = new Statements();
            await Kit(TenantA, asked).Media(g.Slug, contact);
            var looked = Assert.Single(asked.Sent, s => s.Contains("[ClientGalleryContact]"));
            Assert.Contains("[ClientGalleryVisitor]", looked);
        }

        [Fact]
        public async Task Another_site_with_this_sites_ids_and_tokens_reaches_nothing()
        {
            if (Server == null) return;

            var g = await Arrange(TenantA);
            var theirs = await Arrange(TenantB);
            var contact = await Contact(TenantA, g.Slug);
            var content = Kit(TenantA).Context.ClientGalleries.Single().ContentVersion;

            await Assert.ThrowsAsync<NotFoundException>(() => Kit(TenantB).MediaVisibility(g.GalleryId, "hidden", g.Everyone));
            await Assert.ThrowsAsync<NotFoundException>(() => Kit(TenantB).MediaVisibility(theirs.GalleryId, "hidden", g.Everyone));
            await Assert.ThrowsAsync<NotFoundException>(() => Kit(TenantB).PreviewLink(g.GalleryId));
            Assert.Equal(content, Kit(TenantA).Context.ClientGalleries.Single().ContentVersion);
            Assert.False(Kit(TenantA).Context.ClientGalleryMedia.Single(m => m.MediaId == g.Everyone).IsHidden);

            // A's preview, in B: for the same gallery id, and for B's own slug
            var preview = (await Kit(TenantA).PreviewLink(g.GalleryId, "contact")).Token;
            Assert.Equal(g.GalleryId, (await Kit(TenantA).PreviewHead(preview)).Head.GalleryId);
            await Assert.ThrowsAsync<NotFoundException>(() => Kit(TenantB).PreviewHead(preview));
            var media = await Kit(TenantB).Media(theirs.Slug, preview: preview);
            Assert.False(media.Preview);
            Assert.Equal([theirs.Everyone], media.List!.Media.Select(m => m.Id));

            // A's contact, in B: a guest
            Assert.Equal([theirs.Everyone], (await Kit(TenantB).Media(theirs.Slug, contact)).List!.Media.Select(m => m.Id));
        }
    }
}
