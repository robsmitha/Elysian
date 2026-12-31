using System.Text;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Shop;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Elysian.Tests.Shop
{
    /// <summary>A file brought in from start to end: read, looked over, put right, added in the background, and undone</summary>
    public partial class ShopCatalogTests
    {
        private sealed class ImportQueue : IShopImportQueue
        {
            public Queue<ShopImportMessage> Waiting { get; } = new();
            public List<TimeSpan?> Delays { get; } = [];

            public Task EnqueueAsync(ShopImportMessage message, TimeSpan? delay = null, CancellationToken cancellationToken = default)
            {
                Waiting.Enqueue(message);
                Delays.Add(delay);
                return Task.CompletedTask;
            }
        }

        private readonly ImportQueue imports = new();
        private readonly Dictionary<string, ShopPhotoFetch> web = [];
        private readonly List<string> stored = [], removed = [];
        private DateTimeOffset importNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

        private sealed class Clock(Func<DateTimeOffset> now) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => now();
        }

        private ShopImportReader Imports() => new(host.Context, Reader(), new ShopImportSources(), new Clock(() => importNow));

        private ShopImportRunner Runner(bool photos = true)
        {
            var fetcher = new Mock<IShopPhotoFetcher>();
            fetcher.Setup(f => f.FetchAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((string url, CancellationToken _) => web.GetValueOrDefault(url) ?? new ShopPhotoFetch(null, "Not there"));
            var storage = new Mock<IPhotoStorage>();
            storage.Setup(s => s.UploadOriginalAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>())).Callback((string name, byte[] _, CancellationToken _) => stored.Add(name)).Returns(Task.CompletedTask);
            storage.Setup(s => s.DeleteOriginalAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Callback((string name, CancellationToken _) => removed.Add(name)).Returns(Task.CompletedTask);
            return new(host.Context, Imports(), Reader(), imports, host.TenantAccessor, storage.Object, NullLogger<ShopImportRunner>.Instance, photos ? fetcher.Object : null);
        }

        private ShopImportAssistance Assistance() => new(host.Context, helper, new Clock(() => importNow));

        private Helper? helper;

        private sealed class Helper : IShopImportAssistant
        {
            public bool Available => true;
            public int PerDay { get; set; } = 20;
            public List<ShopImportAskColumn> Columns { get; } = [];
            public List<ShopImportAskCell> Cells { get; } = [];
            public IReadOnlyList<ShopImportSaidColumn>? SaysColumns { get; set; }
            public Func<ShopImportAskCell, string?> Says { get; set; } = _ => null;

            public Task<ShopImportSaid<ShopImportSaidColumn>> MatchAsync(IReadOnlyList<ShopImportAskColumn> columns, CancellationToken cancellationToken = default)
            {
                Columns.AddRange(columns);
                return Task.FromResult(new ShopImportSaid<ShopImportSaidColumn>(SaysColumns, SaysColumns == null ? AssistantOutcome.Error : AssistantOutcome.Answered, "m", 100, 10));
            }

            public Task<ShopImportSaid<ShopImportSaidCell>> FixAsync(IReadOnlyList<ShopImportAskCell> cells, CancellationToken cancellationToken = default)
            {
                Cells.AddRange(cells);
                return Task.FromResult(new ShopImportSaid<ShopImportSaidCell>([.. cells.Where(c => Says(c) != null).Select(c => new ShopImportSaidCell(c.Id, Says(c)!)), new(99, "1")], AssistantOutcome.Answered));
            }
        }

        private Task<ShopImportModel> ReadFileAsync(string csv) =>
            new ReadShopImportCommandHandler(host.Context, Imports(), new ShopImportSources(), Assistance()).Handle(new ReadShopImportCommand("items.csv", Encoding.UTF8.GetBytes(csv)), CancellationToken.None);

        private Task<ShopImportModel> SaveImportAsync(ShopImportModel import, ShopImportOptions? options = null, IReadOnlyList<ShopImportColumnInput>? columns = null) =>
            new SaveShopImportCommandHandler(host.Context, Imports()).Handle(new SaveShopImportCommand(import.Id, columns, options), CancellationToken.None);

        private Task<ShopImportModel> StartAsync(ShopImportModel import) =>
            new StartShopImportCommandHandler(host.Context, Imports(), imports, host.TenantAccessor).Handle(new StartShopImportCommand(import.Id), CancellationToken.None);

        private Task<ShopImportModel> ImportAsync(Guid id, string? show = null, int page = 1) =>
            new GetShopImportQueryHandler(host.Context, Imports(), imports, host.TenantAccessor).Handle(new GetShopImportQuery(id, show, page), CancellationToken.None);

        private Task<ShopImportModel> UndoImportAsync(Guid id) =>
            new UndoShopImportCommandHandler(host.Context, Imports(), Reader(), imports, host.TenantAccessor).Handle(new UndoShopImportCommand(id), CancellationToken.None);

        /// <summary>Runs what is queued until there is nothing more, as the host's trigger does</summary>
        private async Task<int> RunAsync()
        {
            var steps = 0;
            while (imports.Waiting.TryDequeue(out var message))
            {
                await new RunShopImportCommandHandler(Runner(), host.TenantAccessor).Handle(new RunShopImportCommand(ShopImportMessage.Deserialize(message.Serialize())), CancellationToken.None);
                Assert.True(++steps < 200, "It never ends");
            }
            host.Context.ChangeTracker.Clear();
            return steps;
        }

        [Fact]
        public async Task A_file_is_looked_over_put_right_and_added_hidden_with_its_categories_counts_and_choices()
        {
            var place = await LocationAsync();
            var read = await ReadFileAsync("Item,Category,Price,Size,Qty,SKU\nTee,Clothes,20,S,5,T-S\nTee,,22,L,3,T-L\nLoaf,Bread,\"12,50\",,,LOAF\nPot,,,,,POT\n");

            Assert.Equal((ShopImportStatuses.Checking, ShopImportMatchedBy.Names), (read.Status, read.MatchedBy));
            var check = read.Check!;
            Assert.Equal((3, 1, 1, 1, 1), (check.Items, check.Ready, check.Look, check.Stopped, check.Fixes));
            Assert.Equal(["Clothes"], check.NewCategories);
            Assert.Equal((2000L, true, 2, 8), (check.Shown[0].FromCents, check.Shown[0].Varies, check.Shown[0].Combinations, check.Shown[0].Count));
            // Nothing is in the shop yet
            Assert.Empty(await host.Context.ShopItems.ToListAsync());

            var right = await new FixShopImportCommandHandler(host.Context, Imports()).Handle(new FixShopImportCommand(read.Id, Suggested: true), CancellationToken.None);
            Assert.Equal((0, 1250L), (right.Check!.Stopped, right.Check.Shown[1].FromCents));

            var started = await StartAsync(right);
            Assert.Equal((ShopImportStatuses.Running, 3), (started.Status, started.Items));
            Assert.Equal(1, await RunAsync());

            var done = await ImportAsync(read.Id);
            Assert.Equal((ShopImportStatuses.Done, 3, 0, 0), (done.Status, done.Added, done.Skipped, done.Failed));
            var catalog = await CatalogAsync();
            Assert.Equal(["Tee", "Loaf", "Pot"], catalog.Items.Select(i => i.Name));
            Assert.All(catalog.Items, i => Assert.Equal(ShopItemStatuses.Hidden, i.Status));
            Assert.Equal(["Clothes", "Bread"], catalog.Categories.Select(c => c.Name));
            var tee = await GetAsync(catalog.Items[0].Id);
            Assert.Equal([("S", (long?)null, "T-S"), ("L", 2200, "T-L")], tee.Variants.Select(v => (v.Label, v.PriceCents, v.Sku!)));
            Assert.Equal((2000L, true), (tee.PriceCents, tee.TracksStock));
            Assert.Equal([5, 3], await host.Context.ShopStock.Where(s => s.BusinessLocationId == place).OrderByDescending(s => s.Available).Select(s => s.Available!.Value).ToListAsync());
            // Nothing of it is on the site, so nothing was published
            Assert.Empty(edge.Calls);
        }

        [Fact]
        public async Task New_items_go_on_the_site_when_asked_except_what_the_file_says_is_off_or_has_no_price_with_one_publish()
        {
            var read = await ReadFileAsync("Name,Price,Status\nLoaf,8,active\nRoll,1,draft\nPot,,active\nCake,30,\n");
            await RunStartedAsync(await SaveImportAsync(read, new ShopImportOptions(OnSite: true)));
            Assert.Equal([("Loaf", ShopItemStatuses.Active), ("Roll", ShopItemStatuses.Hidden), ("Pot", ShopItemStatuses.Hidden), ("Cake", ShopItemStatuses.Active)],
                (await CatalogAsync()).Items.Select(i => (i.Name, i.Status)));
            Assert.Single(edge.Calls, c => c.StartsWith("point:"));
        }

        private async Task RunStartedAsync(ShopImportModel import)
        {
            await StartAsync(import);
            await RunAsync();
        }

        [Fact]
        public async Task What_the_shop_has_is_skipped_updated_or_added_again_as_chosen_and_stock_is_left_alone()
        {
            var place = await LocationAsync();
            var loaf = await AddWholeAsync(new("Loaf", null, 800, Description: "Ours.", Counts: [new(place, 4)], Sku: "LOAF", Barcode: "036000291452", OnSite: true));
            // Its SKU in another case with a zero in front, and its barcode without its own
            const string file = "Name,Price,SKU,Barcode,Qty\nBig loaf,9,0loaf,,20\nRoll,1,ROLL,,7\n";

            await RunStartedAsync(await ReadFileAsync(file));
            Assert.Equal(["Loaf", "Roll"], (await CatalogAsync()).Items.Select(i => i.Name));

            var again = await SaveImportAsync(await ReadFileAsync(file), new ShopImportOptions(ShopImportDuplicates.Update));
            // The columns were matched this way last time
            Assert.Equal((ShopImportMatchedBy.Owner, 2, 0), (again.MatchedBy == ShopImportMatchedBy.Before ? ShopImportMatchedBy.Owner : again.MatchedBy, again.Check!.Updating, again.Check.Adding));
            Assert.Equal("Loaf", again.Check.Shown[0].SameName);
            await RunStartedAsync(again);
            var updated = await GetAsync(loaf.Id);
            // What the file doesn't say stays, and what is on the site stays there
            Assert.Equal(("Big loaf", 900L, "Ours.", ShopItemStatuses.Active, "loaf"), (updated.Name, updated.PriceCents, updated.Description, updated.Status, updated.Slug));
            Assert.Equal(4, (await host.Context.ShopStock.SingleAsync(s => s.ShopVariantId == loaf.Variants[0].Id)).Available);

            await RunStartedAsync(await SaveImportAsync(await ReadFileAsync(file), new ShopImportOptions(ShopImportDuplicates.Update, Stock: true)));
            Assert.Equal(20, (await host.Context.ShopStock.SingleAsync(s => s.ShopVariantId == loaf.Variants[0].Id)).Available);
            Assert.Contains(await host.Context.ShopStockMoves.ToListAsync(), m => m is { Quantity: 16, After: 20, Reason: ShopStockReasons.Imported });

            await RunStartedAsync(await SaveImportAsync(await ReadFileAsync(file), new ShopImportOptions(ShopImportDuplicates.Add)));
            Assert.Equal(4, (await CatalogAsync()).Items.Count);
        }

        [Fact]
        public async Task An_update_adds_a_size_and_refuses_choices_that_arent_the_items()
        {
            var tee = await CreateAsync("Tee", priceCents: 2000);
            var sized = await OptionsAsync(tee.Id, [new(null, "Size", [new(null, "S")])]);
            await VariantsAsync(tee.Id, [new(sized.Variants[0].Id, null, "T-S")]);

            var update = new ShopImportOptions(ShopImportDuplicates.Update);
            var other = await SaveImportAsync(await ReadFileAsync("Name,Price,Color,SKU\nTee,20,Red,T-S\nTee,20,Blue,T-B\n"), update);
            Assert.Equal(ShopImportWriter.OtherChoices, other.Check!.Shown[0].Problems.Single().Message);
            await Assert.ThrowsAsync<ConflictException>(() => StartAsync(other));

            await RunStartedAsync(await SaveImportAsync(await ReadFileAsync("Name,Price,Size,SKU\nTee,20,S,T-S\nTee,24,M,T-M\n"), update));
            var after = await GetAsync(tee.Id);
            Assert.Equal([(sized.Variants[0].Id, "S"), (after.Variants[1].Id, "M")], after.Variants.Select(v => (v.Id, v.Label)));
            Assert.Equal((2000L, 2400L), (after.PriceCents, after.Variants[1].PriceCents ?? 0));
        }

        [Fact]
        public async Task Codes_that_disagree_or_are_used_twice_stop_that_item_only()
        {
            await AddWholeAsync(new("Loaf", null, 800, Sku: "LOAF"));
            await AddWholeAsync(new("Roll", null, 100, Barcode: "036000291452"));
            var read = await ReadFileAsync("Name,Price,SKU,Barcode\nWhich,8,LOAF,036000291452\nPot,5,POT,\nPan,5,pot,\n");
            Assert.Equal([ShopImportFates.Fail, ShopImportFates.Add, ShopImportFates.Fail], read.Check!.Shown.Select(i => i.Fate));
            Assert.Contains("Loaf in your shop and its barcode is on Roll", read.Check.Shown[0].Problems.Single().Message);
            Assert.Equal((2, ""), (read.Check.Shown[2].Problems.Single().Column, read.Check.Shown[2].Problems.Single().Fix));

            await RunStartedAsync(read);
            var done = await ImportAsync(read.Id);
            Assert.Equal((1, 2), (done.Added, done.Failed));
            Assert.Equal([2, 4], done.FailedRows.Select(r => r.Row));
            var file = (await new GetShopImportFailedQueryHandler(host.Context, Imports()).Handle(new GetShopImportFailedQuery(read.Id), CancellationToken.None)).Text;
            Assert.StartsWith("Name,Price,SKU,Barcode,Why it wasn't imported\r\nWhich,8,LOAF,036000291452,Its SKU is on Loaf", file);
        }

        [Fact]
        public async Task It_runs_in_pieces_carries_on_after_a_restart_and_adds_nothing_twice()
        {
            var read = await ReadFileAsync("Name,Price\n" + string.Concat(Enumerable.Range(1, 60).Select(i => $"Item {i},{i}\n")));
            Assert.Equal((50, 60), (read.Check!.Shown.Count, read.Check.ShownTotal));
            Assert.Equal(10, (await ImportAsync(read.Id, page: 2)).Check!.Shown.Count);
            await StartAsync(read);
            await Assert.ThrowsAsync<ConflictException>(() => StartAsync(read));

            // The same message handed out twice, and another file started meanwhile
            var first = imports.Waiting.Peek();
            Assert.Equal("25 items", await Runner().StepAsync(first.ImportId, CancellationToken.None));
            Assert.Equal("25 items", await Runner().StepAsync(first.ImportId, CancellationToken.None));
            var other = await ReadFileAsync("Name,Price\nLoaf,8\n");
            Assert.Equal(StartShopImportCommandHandler.Busy, (await Assert.ThrowsAsync<ConflictException>(() => StartAsync(other))).Message);

            // It lost its place in the queue: looking at it puts it back
            imports.Waiting.Clear();
            importNow = importNow.AddMinutes(6);
            Assert.Equal(50, (await ImportAsync(read.Id)).Added);
            Assert.Single(imports.Waiting);
            await RunAsync();
            Assert.Equal((ShopImportStatuses.Done, 60), ((await ImportAsync(read.Id)).Status, (await ImportAsync(read.Id)).Added));
            Assert.Equal(60, (await CatalogAsync()).Items.Select(i => i.Name).Distinct().Count());
        }

        [Fact]
        public async Task A_shop_that_is_nearly_full_takes_what_fits_and_says_which_dont()
        {
            host.Context.ShopItems.AddRange(Enumerable.Range(0, 499).Select(i => new ShopItem { ShopItemId = Guid.NewGuid(), Name = $"Old {i}", Slug = $"old-{i}", SortOrder = i }));
            host.Context.ShopCategories.AddRange(Enumerable.Range(0, 39).Select(i => new ShopCategory { ShopCategoryId = Guid.NewGuid(), Name = $"C{i}", Slug = $"c{i}", SortOrder = i }));
            await host.Context.SaveChangesAsync();
            var read = await ReadFileAsync("Name,Price,Category\nLoaf,8,Bread\nRoll,1,Rolls\n");
            Assert.Equal((1, 1, 1), (read.Check!.Room, read.Check.Adding, read.Check.Stopped));
            Assert.Contains("can hold 500 items", read.Check.Shown[1].Problems.Single().Message);
            await RunStartedAsync(read);
            Assert.Equal(500, await host.Context.ShopItems.CountAsync());
        }

        [Fact]
        public async Task An_import_is_undone_but_for_what_was_changed_or_ordered_since()
        {
            var read = await ReadFileAsync("Name,Price\nLoaf,8\nRoll,1\nCake,30\n");
            await RunStartedAsync(read);
            var items = (await CatalogAsync()).Items.ToDictionary(i => i.Name, i => i.Id);
            // Putting one on the site is not changing it, and publishing touches its row
            await StatusAsync(items["Loaf"], ShopItemStatuses.Active);
            await UpdateAsync(items["Roll"], new(items["Roll"], "Dinner roll", null, null, null, null, 150));
            host.Context.ShopOrders.Add(new ShopOrder { ShopOrderId = Guid.NewGuid(), Lines = [new ShopOrderLine { ShopOrderLineId = Guid.NewGuid(), ShopItemId = items["Cake"], ShopVariantId = Guid.NewGuid(), Name = "Cake" }] });
            await FillAndSaveAsync();

            Assert.NotNull((await ImportAsync(read.Id)).UndoUntil);
            var undone = await UndoImportAsync(read.Id);
            Assert.Equal((ShopImportStatuses.Undone, null), (undone.Status, undone.UndoUntil));
            Assert.Equal([("Dinner roll", ShopBulk.ChangedSince), ("Cake", UndoShopImportCommandHandler.Ordered)], undone.Kept.Select(k => (k.Name, k.Reason)));
            Assert.Equal(["Dinner roll", "Cake"], (await CatalogAsync()).Items.Select(i => i.Name));
            await Assert.ThrowsAsync<ConflictException>(() => UndoImportAsync(read.Id));

            var late = await ReadFileAsync("Name,Price\nPot,8\n");
            await RunStartedAsync(late);
            importNow = importNow.AddDays(8);
            Assert.Null((await ImportAsync(late.Id)).UndoUntil);
            await Assert.ThrowsAsync<ConflictException>(() => UndoImportAsync(late.Id));
        }

        /// <summary>Whatever an order needs that this doesn't care about</summary>
        private async Task FillAndSaveAsync()
        {
            foreach (var entry in host.Context.ChangeTracker.Entries().Where(e => e.State == EntityState.Added))
            {
                foreach (var property in entry.Properties.Where(p => !p.Metadata.IsNullable && p.Metadata.ClrType == typeof(string) && p.CurrentValue == null && p.Metadata.Name != "TenantId"))
                {
                    property.CurrentValue = "x";
                }
            }
            await host.Context.SaveChangesAsync();
        }

        [Fact]
        public async Task Photos_come_after_their_items_a_few_at_a_time_and_one_that_cant_leaves_its_item()
        {
            byte[] jpg = [0xFF, 0xD8, 0xFF, 1, 2, 3];
            web["https://a.example.com/loaf%20one.JPG?x=1"] = new(jpg);
            web["https://a.example.com/shared"] = new([.. "RIFF"u8, 0, 0, 0, 0, .. "WEBP"u8, 0]);
            web["https://a.example.com/page"] = new("<html>"u8.ToArray());
            web["https://a.example.com/busy.jpg"] = new(null, "Busy", Again: true);
            var read = await ReadFileAsync("Name,Price,Photos\nLoaf,8,https://a.example.com/loaf%20one.JPG?x=1 https://a.example.com/shared\nRoll,1,https://a.example.com/shared\nPot,5,https://a.example.com/page https://a.example.com/busy.jpg\n");
            await StartAsync(read);
            Assert.Equal("Every item is in", await Runner().StepAsync(read.Id, CancellationToken.None));
            var early = await ImportAsync(read.Id);
            Assert.Equal((ShopImportStatuses.Photos, 5, 3), (early.Status, early.PhotosWaiting, (await CatalogAsync()).Items.Count));
            await RunAsync();
            Assert.Contains(ShopImportRunner.PhotoGap, imports.Delays);

            var done = await ImportAsync(read.Id);
            Assert.Equal((ShopImportStatuses.Done, 3, 2), (done.Status, done.PhotosAdded, done.PhotosFailed.Count));
            Assert.All(done.PhotosFailed, p => Assert.Equal("Pot", p.Item));
            // Fetched once, shown by two
            Assert.Equal(2, stored.Count);
            var photos = await host.Context.Photos.Where(p => p.Status == PhotoStatus.Uploaded).ToListAsync();
            var own = photos.Single(p => p.OriginalFileName == "loaf one.jpg").OriginalBlobName;
            Assert.Contains(own, stored);
            Assert.Contains(photos, p => p.OriginalBlobName == own && p.Category == ShopCatalogs.PhotoCategory && p.OriginalFileSize == jpg.Length);
            var items = (await CatalogAsync()).Items;
            Assert.Equal([2, 1, 0], items.Select(i => i.Photos));

            // Undone, its photos and their files go too, but not one that something kept still shows
            await UpdateAsync(items[1].Id, new(items[1].Id, "Dinner roll", null, null, null, null, 150));
            await UndoImportAsync(read.Id);
            await RunAsync();
            Assert.Equal([own], removed);
            Assert.Equal(1, (await CatalogAsync()).Items.Single().Photos);
        }

        [Fact]
        public async Task Old_rows_are_forgotten_and_an_import_nobody_started_is_left()
        {
            var done = await ReadFileAsync("Name,Price\nLoaf,8\n");
            await RunStartedAsync(done);
            var left = await ReadFileAsync("Name,Price\nRoll,8\n");
            // Another file takes the place of one that waits
            var newer = await ReadFileAsync("Name,Price\nPot,8\n");
            Assert.Equal(ShopImportStatuses.Dropped, (await ImportAsync(left.Id)).Status);
            await Assert.ThrowsAsync<ConflictException>(() => SaveImportAsync(left, new ShopImportOptions()));
            Assert.Equal([newer.Id, done.Id], (await new GetShopImportsQueryHandler(host.Context, Imports(), new ShopImportSources()).Handle(new GetShopImportsQuery(), CancellationToken.None)).Imports.Select(i => i.Id).OrderBy(i => i == done.Id));

            importNow = importNow.AddDays(31);
            await Runner().TidyAsync(CancellationToken.None);
            Assert.Empty(await host.Context.ShopImportRows.ToListAsync());
            Assert.Equal((ShopImportStatuses.Dropped, 1), ((await ImportAsync(newer.Id)).Status, (await ImportAsync(done.Id)).Added));
        }

        [Fact]
        public async Task The_assistant_matches_what_names_cant_is_held_to_our_fields_and_never_sees_peoples_details()
        {
            const string file = "Naam,Prijs,Leverancier tel,Klant,Qty,Label\nBrood,8,555-123-4567,jan@example.com,3,x\n";
            helper = new()
            {
                // A field that isn't one, a column that isn't there, one that wasn't sent, a second price, and one of a layout's own
                SaysColumns = [new(0, "name", true), new(1, "price", false), new(5, "price", true), new(5, "tenant", true), new(40, "sku", true), new(3, "sku", true), new(5, "parent", true), new(4, "count", true)],
            };
            var read = await ReadFileAsync(file);
            Assert.Equal([0, 1, 4, 5], helper.Columns.Select(c => c.Column));
            Assert.DoesNotContain(helper.Columns.SelectMany(c => c.Samples), s => s.Contains("555") || s.Contains('@'));
            Assert.Equal((ShopImportMatchedBy.Assistant, false), (read.MatchedBy, read.NeedsName));
            Assert.Equal([("name", true), ("price", false), (null, true), (null, true), ("count", true), (null, true)], read.Columns.Select(c => (c.Field, c.Sure)));
            var used = await host.Context.AssistantUsages.SingleAsync();
            Assert.Equal((ShopImportAssistance.User, 100, 10, AssistantOutcome.Answered), (used.UserId, used.InputTokens, used.OutputTokens, used.Outcome));

            // No answer, past today's files, or nothing to ask: the names, and the same page
            helper = new();
            Assert.Equal(ShopImportMatchedBy.Names, (await ReadFileAsync(file)).MatchedBy);
            Assert.NotEmpty(helper.Columns);
            helper = new() { PerDay = 2, SaysColumns = [new(0, "name", true)] };
            Assert.Equal(ShopImportMatchedBy.Names, (await ReadFileAsync(file)).MatchedBy);
            helper = new() { SaysColumns = [new(1, "name", true)] };
            Assert.Equal(ShopImportMatchedBy.Names, (await ReadFileAsync("Name,Price\nLoaf,8\n")).MatchedBy);
            Assert.Empty(helper.Columns);
            // It found no name, and the headings say which it is
            helper = new() { SaysColumns = [new(1, "price", true)] };
            Assert.False((await ReadFileAsync("Item,Was kost,Tint\nLoaf,8,x\n")).NeedsName);
        }

        [Fact]
        public async Task Its_ideas_for_cells_are_checked_offered_once_and_changed_only_when_accepted()
        {
            helper = new() { Says = c => c.Found switch { "eight dollars" => "8.00", "a dozen" => "12", "about ten" => "ten", _ => "5.00" } };
            await LocationAsync();
            var read = await ReadFileAsync("Name,Price,Qty,Barcode\nLoaf,eight dollars,a dozen,\nRoll,about ten,,\nCake,€30,,\nPie,9,,12345\n");
            // The count and the barcode can be left out
            Assert.Equal((4, 2), (read.Check!.Stopped, read.Check.Fixes));
            Task<ShopImportModel> Suggest() => new SuggestShopImportCommandHandler(host.Context, Imports(), Assistance()).Handle(new SuggestShopImportCommand(read.Id), CancellationToken.None);
            var offered = await Suggest();
            await Suggest();
            // Not another currency, and not a code
            Assert.Equal(["eight dollars", "a dozen", "about ten"], helper.Cells.Select(c => c.Found));
            Assert.Equal([("8.00", true), ("12", true)], offered.Check!.Shown[0].Problems.Select(p => (p.Fix, p.Guessed)));
            Assert.Null(offered.Check.Shown[1].Problems.Single().Fix);
            Assert.Equal((4, 3), (offered.Check.Stopped, offered.Check.Fixes));

            var accepted = await new FixShopImportCommandHandler(host.Context, Imports()).Handle(new FixShopImportCommand(read.Id, Suggested: true), CancellationToken.None);
            Assert.Equal((800L, 12, 0), (accepted.Check!.Shown[0].FromCents, accepted.Check.Shown[0].Count, accepted.Check.Shown[0].Problems.Count));
            // Its column became something else: the idea was about a price
            Assert.DoesNotContain((await SaveImportAsync(read, columns: [new(0, "name"), new(1, "cost")])).Check!.Shown.SelectMany(i => i.Problems), p => p.Guessed);
        }

        [Fact]
        public async Task Columns_are_changed_by_hand_kept_for_the_next_file_and_counts_ask_whose_they_are()
        {
            var (mill, quay) = (await LocationAsync(), await LocationAsync("Quay Road"));
            var read = await ReadFileAsync("Naam,Prijs,Qty\nBrood,8,5\n");
            Assert.True(read.NeedsName);
            Assert.Equal(StartShopImportCommandHandler.NeedsName, (await Assert.ThrowsAsync<ConflictException>(() => StartAsync(read))).Message);
            ShopImportColumnInput[] columns = [new(0, ShopImportFields.Name), new(1, ShopImportFields.Price), new(2, ShopImportFields.Count)];
            var matched = await SaveImportAsync(read, columns: columns);
            Assert.True(matched.NeedsLocation);
            Assert.Equal(ShopImportItems.NoLocation, matched.Check!.Shown[0].Problems.Single().Message);
            var placed = await SaveImportAsync(read, new ShopImportOptions(LocationId: quay));
            Assert.Equal((false, 0), (placed.NeedsLocation, placed.Check!.Stopped));
            await RunStartedAsync(placed);
            Assert.Equal((quay, 5), (await host.Context.ShopStock.Select(s => new { s.BusinessLocationId, s.Available }).SingleAsync()) is var s ? (s.BusinessLocationId, s.Available!.Value) : default);

            var next = await ReadFileAsync("Naam,Prijs,Qty\nTaart,30,1\n");
            Assert.Equal((ShopImportMatchedBy.Before, false), (next.MatchedBy, next.NeedsName));

            var rules = new SaveShopImportCommandValidator();
            Assert.True(rules.Validate(new SaveShopImportCommand(read.Id, columns, null)).IsValid);
            Assert.Contains("both Price", rules.Validate(new SaveShopImportCommand(read.Id, [new(0, "price"), new(1, "price")], null)).Errors.Single().ErrorMessage);
            Assert.False(rules.Validate(new SaveShopImportCommand(read.Id, [new(0, "tenant")], null)).IsValid);
        }
    }
}
