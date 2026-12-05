using System;

namespace Service
{
    // The AU9000 capture path returns a tightly packed NV12 image (interleaved U,V).
    // Only the edge patches are converted; no full RGB image allocation is needed.
    static class LegacyYuv
    {
        public static EdgeFrame Edges(byte[] y, byte[] uv, int width, int height)
        {
            if (width < 2 || height < 2 || (width & 1) != 0 || (height & 1) != 0)
                throw new ArgumentOutOfRangeException(nameof(width));
            int pixels = checked(width * height);
            if (y == null || y.Length < pixels || uv == null || uv.Length < pixels / 2)
                throw new ArgumentException("NV12 planes are shorter than the frame dimensions");
            int h = Config.TargetCaptureW, v = Config.TargetCaptureH;
            byte[] rgb = new byte[(h + v) * 6];
            int insetX = Config.EdgeInsetSidePx * width / 3840;
            int insetY = Config.EdgeInsetTopBottomPx * height / 2160;
            int index = 0;
            for (int i = 0; i < h; i++) Patch((2 * i + 1) * width / (2 * h), insetY);
            for (int i = 0; i < v; i++) Patch(width - 1 - insetX, (2 * i + 1) * height / (2 * v));
            for (int i = h - 1; i >= 0; i--) Patch((2 * i + 1) * width / (2 * h), height - 1 - insetY);
            for (int i = v - 1; i >= 0; i--) Patch(insetX, (2 * i + 1) * height / (2 * v));
            return new EdgeFrame(h, v, rgb);

            void Patch(int cx, int cy)
            {
                int r = 0, g = 0, b = 0, n = 0;
                for (int yy = Math.Max(0, cy - 1); yy <= Math.Min(height - 1, cy + 1); yy++)
                    for (int xx = Math.Max(0, cx - 1); xx <= Math.Min(width - 1, cx + 1); xx++)
                    {
                        int chroma = (yy / 2) * width + (xx / 2) * 2;
                        Pixel(y[yy * width + xx], uv[chroma], uv[chroma + 1], out byte red, out byte green, out byte blue);
                        r += red; g += green; b += blue; n++;
                    }
                rgb[index++] = (byte)(r / n);
                rgb[index++] = (byte)(g / n);
                rgb[index++] = (byte)(b / n);
            }
        }

        // Full-range BT.601, verified with known red/green/blue UI patches on AU9000.
        internal static void Pixel(int y, int u, int v, out byte r, out byte g, out byte b)
        {
            int d = u - 128, e = v - 128;
            r = Clamp(y + ((359 * e + 128) >> 8));
            g = Clamp(y - ((88 * d + 183 * e + 128) >> 8));
            b = Clamp(y + ((454 * d + 128) >> 8));
        }
        static byte Clamp(int value) => (byte)Math.Max(0, Math.Min(255, value));
    }
}
