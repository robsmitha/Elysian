namespace Elysian.Application.Features.ClientGalleries
{
    /// <summary>
    /// Where a watermark goes on one image (docs/gallery-delivery/PLAN.md, "Phase 6 contract", "Drawing").
    /// The admin app's <c>placeMark</c> (admin/src/galleryWatermark.ts) does the same arithmetic, and both test
    /// suites hold the same file of cases, so the preview and the photos can't drift apart.
    /// </summary>
    public static class ClientGalleryWatermarkLayout
    {
        /// <summary>
        /// The mark's box and every place it is drawn. A corner or the centre is one place; repeated is every
        /// tile that has any of itself on the photo, row by row, left to right. Tiles at the edges are cut by
        /// the photo's edge, so a place may start left of or above the photo.
        /// </summary>
        /// <param name="width">The image's width (W)</param>
        /// <param name="height">The image's height (H)</param>
        /// <param name="markWidth">The mark image's own width (w0)</param>
        /// <param name="markHeight">The mark image's own height (h0)</param>
        /// <param name="position">One of <see cref="ClientGalleryWatermarkPositions"/></param>
        /// <param name="sizePercent">The mark's longer side as a share of the photo's shorter side (s)</param>
        public static ClientGalleryWatermarkPlacement Place(int width, int height, int markWidth, int markHeight, string position, int sizePercent)
        {
            var shorter = (long)Math.Min(width, height);
            var longSide = Math.Max(1, RoundDiv(shorter * sizePercent, 100));
            int mw, mh;
            if (markWidth >= markHeight)
            {
                mw = longSide;
                mh = Math.Max(1, RoundDiv((long)longSide * markHeight, markWidth));
            }
            else
            {
                mh = longSide;
                mw = Math.Max(1, RoundDiv((long)longSide * markWidth, markHeight));
            }
            var margin = RoundDiv(shorter * 4, 100);
            var centreX = FloorDiv(width - mw, 2);
            var centreY = FloorDiv(height - mh, 2);

            switch (position)
            {
                case ClientGalleryWatermarkPositions.TopLeft:
                    return new(longSide, mw, mh, margin, 0, [(margin, margin)]);
                case ClientGalleryWatermarkPositions.TopRight:
                    return new(longSide, mw, mh, margin, 0, [(width - margin - mw, margin)]);
                case ClientGalleryWatermarkPositions.BottomLeft:
                    return new(longSide, mw, mh, margin, 0, [(margin, height - margin - mh)]);
                case ClientGalleryWatermarkPositions.Center:
                    return new(longSide, mw, mh, margin, 0, [(centreX, centreY)]);
                case ClientGalleryWatermarkPositions.Tiled:
                    break;
                default:
                    return new(longSide, mw, mh, margin, 0, [(width - margin - mw, height - margin - mh)]);
            }

            var gap = RoundDiv(shorter * 8, 100);
            var stepX = mw + gap;
            var stepY = mh + gap;
            var rows = CeilDiv(height, stepY);
            var columns = CeilDiv(width, stepX) + 1;
            var tiles = new List<(int X, int Y)>();
            for (var i = -rows; i <= rows; i++)
            {
                var shift = Math.Abs(i) % 2 == 1 ? FloorDiv(stepX, 2) : 0;
                var y = centreY + i * stepY;
                for (var j = -columns; j <= columns; j++)
                {
                    var x = centreX + shift + j * stepX;
                    if (x < width && x + mw > 0 && y < height && y + mh > 0)
                    {
                        tiles.Add((x, y));
                    }
                }
            }
            return new(longSide, mw, mh, margin, gap, tiles);
        }

        /// <summary>r(a / b) = floor(a / b + 0.5), for b &gt; 0, in whole numbers so both sides agree to the pixel</summary>
        private static int RoundDiv(long a, long b) => (int)FloorDiv(2 * a + b, 2 * b);

        private static int FloorDiv(int a, int b) => (int)FloorDiv((long)a, b);

        private static long FloorDiv(long a, long b) => a >= 0 ? a / b : -((-a + b - 1) / b);

        private static int CeilDiv(int a, int b) => (a + b - 1) / b;
    }

    /// <param name="Long">The mark's longer side (L)</param>
    /// <param name="Width">The mark's width as drawn (mw)</param>
    /// <param name="Height">The mark's height as drawn (mh)</param>
    /// <param name="Margin">From the photo's edges to a corner mark (m)</param>
    /// <param name="Gap">Between repeated tiles (g); 0 for one mark</param>
    /// <param name="Tiles">The top left corner of every place the mark is drawn</param>
    public record ClientGalleryWatermarkPlacement(int Long, int Width, int Height, int Margin, int Gap, IReadOnlyList<(int X, int Y)> Tiles);

    public static class ClientGalleryWatermarkPositions
    {
        public const string BottomRight = "bottom-right";
        public const string BottomLeft = "bottom-left";
        public const string TopRight = "top-right";
        public const string TopLeft = "top-left";
        public const string Center = "center";
        public const string Tiled = "tiled";

        public static readonly IReadOnlyList<string> All = [BottomRight, BottomLeft, TopRight, TopLeft, Center, Tiled];
    }

    public static class ClientGalleryWatermarkKinds
    {
        public const string Logo = "logo";
        public const string Text = "text";
        public const string None = "none";
    }
}
