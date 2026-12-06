using System.Text.Json;
using Elysian.Application.Features.ClientGalleries;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// The watermark's placement (Phase 6 contract, "Drawing"). The cases file is the admin app's
    /// (admin/test/fixtures/watermark-layout-cases.json in elysian-platform), copied here unchanged, so
    /// <c>placeMark</c> and <see cref="ClientGalleryWatermarkLayout.Place"/> are held to the same answers.
    /// </summary>
    public class ClientGalleryWatermarkLayoutTests
    {
        public static IEnumerable<object[]> Cases()
        {
            using var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "ClientGalleries", "watermark-layout-cases.json")));
            foreach (var c in file.RootElement.GetProperty("cases").EnumerateArray())
            {
                yield return [c.GetProperty("name").GetString()!, c.GetRawText()];
            }
        }

        [Theory]
        [MemberData(nameof(Cases))]
        public void Every_case_in_the_shared_file_has_the_same_answer(string name, string json)
        {
            var c = JsonDocument.Parse(json).RootElement;
            var photo = c.GetProperty("photo");
            var mark = c.GetProperty("mark");
            var answer = c.GetProperty("answer");

            var placed = ClientGalleryWatermarkLayout.Place(
                photo.GetProperty("width").GetInt32(), photo.GetProperty("height").GetInt32(),
                mark.GetProperty("width").GetInt32(), mark.GetProperty("height").GetInt32(),
                c.GetProperty("position").GetString()!, c.GetProperty("size").GetInt32());

            Assert.True(answer.GetProperty("long").GetInt32() == placed.Long, name);
            Assert.Equal(answer.GetProperty("width").GetInt32(), placed.Width);
            Assert.Equal(answer.GetProperty("height").GetInt32(), placed.Height);
            Assert.Equal(answer.GetProperty("margin").GetInt32(), placed.Margin);
            Assert.Equal(answer.GetProperty("gap").GetInt32(), placed.Gap);
            var tiles = answer.GetProperty("tiles").EnumerateArray().Select(t => (t[0].GetInt32(), t[1].GetInt32())).ToList();
            Assert.Equal(tiles, placed.Tiles);
        }

        [Fact]
        public void The_shared_file_holds_the_contracts_table()
        {
            var names = Cases().Select(c => (string)c[0]).ToList();
            Assert.True(names.Count >= 5 + 6 + 6 + 4 * 6);
        }

        [Fact]
        public void Halves_round_up_not_to_even()
        {
            // 1365 * 50 / 100 = 682.5: .NET's Math.Round would give 682
            var centre = ClientGalleryWatermarkLayout.Place(1365, 2048, 2400, 240, ClientGalleryWatermarkPositions.Center, 50);
            Assert.Equal(683, centre.Long);
            Assert.Equal((341, 990), centre.Tiles.Single());

            var topLeft = ClientGalleryWatermarkLayout.Place(2048, 1365, 300, 900, ClientGalleryWatermarkPositions.TopLeft, 10);
            Assert.Equal(137, topLeft.Long);
            Assert.Equal((46, 137), (topLeft.Width, topLeft.Height));
        }

        [Theory]
        [InlineData("bottom-right")]
        [InlineData("bottom-left")]
        [InlineData("top-right")]
        [InlineData("top-left")]
        [InlineData("center")]
        public void A_single_mark_stays_inside_the_photo_at_the_largest_size(string position)
        {
            foreach (var (w, h) in new[] { (16, 16), (400, 267), (267, 400), (2048, 1365), (1, 1), (3, 1000) })
            {
                var placed = ClientGalleryWatermarkLayout.Place(w, h, 1000, 400, position, 80);
                var (x, y) = placed.Tiles.Single();
                Assert.True(x >= 0 && y >= 0 && x + placed.Width <= w && y + placed.Height <= h, $"{w}x{h} {position}");
            }
        }

        [Fact]
        public void Every_repeated_tile_touches_the_photo_and_rows_are_staggered()
        {
            var placed = ClientGalleryWatermarkLayout.Place(800, 533, 500, 500, ClientGalleryWatermarkPositions.Tiled, 15);
            Assert.Equal((80, 80, 43), (placed.Width, placed.Height, placed.Gap));
            Assert.Contains((360, 226), placed.Tiles);
            Assert.All(placed.Tiles, t => Assert.True(t.X < 800 && t.X + 80 > 0 && t.Y < 533 && t.Y + 80 > 0));
            var rows = placed.Tiles.GroupBy(t => t.Y).ToList();
            Assert.Equal(rows.Select(r => r.Key).OrderBy(y => y), rows.Select(r => r.Key));
            // An odd row is half a step (floor(123 / 2) = 61) along from an even one
            Assert.Equal(61, ((rows[1].First().X - rows[0].First().X) % 123 + 123) % 123);
        }

        [Fact]
        public void An_unknown_position_is_drawn_bottom_right()
        {
            var unknown = ClientGalleryWatermarkLayout.Place(2048, 1365, 1000, 400, "middle", 20);
            Assert.Equal((1720, 1201), unknown.Tiles.Single());
        }
    }
}
