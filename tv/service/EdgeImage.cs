using System;

namespace Service
{
    // Turns an EdgeFrame into a small RGB image for image-based receivers (HyperHDR).
    //
    // HyperHDR assigns each LED a rectangle of the input image (its own LED layout) and
    // averages the pixels inside; it does no interpolation of its own. So every pixel here
    // takes its color from the nearest screen edge, linearly interpolated along that edge
    // between the neighbouring samples. The first and last sample of an edge map to its
    // corners, like LEDController::interpolateSide on the ESP32, so both outputs look alike.
    // Which edge "owns" a pixel is decided by pixel distance, so the result does not depend
    // on the LED area depth configured in HyperHDR.
    static class EdgeImage
    {
        public const int MinSize = 8;
        public const int MaxSize = 256;

        // Renders into a new width × height × 3 byte array (row-major, RGB).
        public static byte[] Render(EdgeFrame frame, int width, int height)
        {
            if (width < MinSize || width > MaxSize) throw new ArgumentOutOfRangeException(nameof(width));
            if (height < MinSize || height > MaxSize) throw new ArgumentOutOfRangeException(nameof(height));
            return Render(frame, width, height, new byte[width * height * 3]);
        }

        // Renders into img (exactly width × height × 3 bytes), overwriting every pixel, so the
        // HyperHDR sender can reuse one buffer for every frame. Returns img.
        public static byte[] Render(EdgeFrame frame, int width, int height, byte[] img)
        {
            if (width < MinSize || width > MaxSize) throw new ArgumentOutOfRangeException(nameof(width));
            if (height < MinSize || height > MaxSize) throw new ArgumentOutOfRangeException(nameof(height));
            if (img == null || img.Length != width * height * 3) throw new ArgumentException("img must be width*height*3 bytes", nameof(img));

            // A pixel's colour depends only on its column (top and bottom edges) or its row
            // (left and right): each edge is interpolated once into a line, and the pixels copy
            // from it. Interpolating every pixel took ~1.5 µs a pixel on a QN92D, 15% of a core
            // for 160×90 at 7 fps.
            var rgb = frame.Rgb;
            Span<byte> top = stackalloc byte[width * 3], bottom = stackalloc byte[width * 3];
            Span<byte> left = stackalloc byte[height * 3], right = stackalloc byte[height * 3];
            for (int x = 0; x < width; x++)
            {
                Sample(rgb, frame.TopOffset, frame.H, (double)x / (width - 1), top, x * 3);
                Sample(rgb, frame.BottomOffset, frame.H, (double)(width - 1 - x) / (width - 1), bottom, x * 3);
            }
            for (int y = 0; y < height; y++)
            {
                Sample(rgb, frame.RightOffset, frame.V, (double)y / (height - 1), right, y * 3);
                Sample(rgb, frame.LeftOffset, frame.V, (double)(height - 1 - y) / (height - 1), left, y * 3);
            }

            int o = 0;
            for (int y = 0; y < height; y++)
            {
                // Twice the distance from the pixel centre to each edge, so it stays an integer.
                int dTop = 2 * y + 1, dBottom = 2 * (height - y) - 1;
                for (int x = 0; x < width; x++, o += 3)
                {
                    int dLeft = 2 * x + 1, dRight = 2 * (width - x) - 1;
                    int min = Math.Min(Math.Min(dTop, dBottom), Math.Min(dLeft, dRight));
                    ReadOnlySpan<byte> px = min == dTop ? top.Slice(x * 3, 3)
                        : min == dRight ? right.Slice(y * 3, 3)
                        : min == dBottom ? bottom.Slice(x * 3, 3)
                        : left.Slice(y * 3, 3);
                    img[o] = px[0]; img[o + 1] = px[1]; img[o + 2] = px[2];
                }
            }
            return img;
        }

        // Linear interpolation between neighbouring samples of one edge.
        private static void Sample(byte[] rgb, int baseOffset, int count, double s, Span<byte> dst, int o)
        {
            if (count == 1)
            {
                dst[o] = rgb[baseOffset]; dst[o + 1] = rgb[baseOffset + 1]; dst[o + 2] = rgb[baseOffset + 2];
                return;
            }
            double t = s * (count - 1);
            int lo = Math.Min((int)t, count - 1);
            int hi = Math.Min(lo + 1, count - 1);
            double f = t - lo;
            int a = baseOffset + lo * 3, b = baseOffset + hi * 3;
            for (int c = 0; c < 3; c++)
                dst[o + c] = (byte)Math.Round(rgb[a + c] + (rgb[b + c] - rgb[a + c]) * f);
        }
    }
}
