using System;

namespace Service
{
    // Where a video-plane frame sits in its buffers. Width and height are in pixels, the pitches
    // in bytes per row; the chroma plane is NV12 (interleaved U, V at half resolution).
    readonly struct PlaneGeometry
    {
        public readonly int W, H, YPitch, CPitch;
        public PlaneGeometry(int w, int h, int yPitch, int cPitch) { W = w; H = h; YPitch = yPitch; CPitch = cPitch; }
    }

    // Turns a video-plane frame (NV12) into the 2 × (h + v) edge samples of an EdgeFrame, at the
    // same spots the hardware capture (Capture.Run) measures, so both sources light the strip
    // the same way. Tizen-independent, so it is unit-tested in CI.
    static class Nv12EdgeSampler
    {
        // The largest plane the capture library writes (960×540), as Samsung's own code sizes it.
        public const int MaxW = 960, MaxH = 540;
        // Smaller than this is not a picture but a misread size.
        public const int MinW = 64, MinH = 64;

        // Capture.Run's spots, as fractions of the screen: it places 16 px blocks on a
        // 3840×2160 screen, Config.EdgeInsetSidePx / EdgeInsetTopBottomPx in from the edges.
        private const double PpiW = 3840, PpiH = 2160, PpiBlock = 16;

        // Centres of the samples in EdgeFrame order: top L→R, right T→B, bottom R→L, left B→T.
        public static (double x, double y)[] Centres(int h, int v)
        {
            double top = (Config.EdgeInsetTopBottomPx + PpiBlock / 2) / PpiH;
            double bottom = (PpiH - PpiBlock - Config.EdgeInsetTopBottomPx + PpiBlock / 2) / PpiH;
            double left = (Config.EdgeInsetSidePx + PpiBlock / 2) / PpiW;
            double right = (PpiW - PpiBlock - Config.EdgeInsetSidePx + PpiBlock / 2) / PpiW;

            var c = new (double, double)[2 * (h + v)];
            int k = 0;
            for (int i = 0; i < h; i++) c[k++] = ((i + 0.5) / h, top);
            for (int i = 0; i < v; i++) c[k++] = (right, (i + 0.5) / v);
            for (int i = 0; i < h; i++) c[k++] = ((h - 1 - i + 0.5) / h, bottom);
            for (int i = 0; i < v; i++) c[k++] = (left, (v - 1 - i + 0.5) / v);
            return c;
        }

        // The frame's geometry from what the capture call returned, or false if this frame can't
        // be read safely. retW × retH of 0 × 0 with a filled buffer happens on some TVs every other
        // call (2020 TU7000): the last good size is used then. A pitch under w (not reported) is
        // taken as w. The frame must fit the yBytes / cBytes buffers, or it is not read at all.
        public static bool TryResolve(int retW, int retH, int retYPitch, int retCPitch, int yBytes, int cBytes,
            ref int lastW, ref int lastH, out PlaneGeometry g)
        {
            g = default;
            int w = retW, h = retH;
            if (w == 0 && h == 0) { w = lastW; h = lastH; }
            if (w < MinW || w > MaxW || h < MinH || h > MaxH) return false;
            w &= ~1; h &= ~1;   // NV12 chroma covers 2×2 pixels
            int yPitch = retYPitch >= w ? retYPitch : w;
            int cPitch = retCPitch >= w ? retCPitch : w;
            if ((long)yPitch * h > yBytes || (long)cPitch * (h / 2) > cBytes) return false;
            lastW = w; lastH = h;
            g = new PlaneGeometry(w, h, yPitch, cPitch);
            return true;
        }

        // Averages a block around each centre and converts it to RGB into rgb (3 bytes per
        // sample, EdgeFrame order). False, with rgb untouched, if the buffers are too small for g.
        // fullRange: the planes use 0–255 (the screen capture) rather than video range (16–235).
        public static bool Sample(ReadOnlySpan<byte> y, ReadOnlySpan<byte> uv, PlaneGeometry g, int h, int v, Span<byte> rgb, bool fullRange = false)
        {
            int n = 2 * (h + v);
            if (rgb.Length < n * 3) throw new ArgumentException("rgb is too small", nameof(rgb));
            if (g.W < 2 || g.H < 2 || g.YPitch < g.W || g.CPitch < g.W
                || (long)g.YPitch * g.H > y.Length || (long)g.CPitch * (g.H / 2) > uv.Length)
                return false;

            // ~24×24 px on a 960×540 plane; even, so it maps onto whole chroma samples.
            int bw = Math.Max(2, g.W / 40) & ~1;
            int bh = Math.Max(2, g.H / 22) & ~1;
            var centres = Centres(h, v);
            for (int i = 0; i < n; i++)
            {
                int x0 = Clamp((int)Math.Round(centres[i].x * g.W) - bw / 2, 0, g.W - bw) & ~1;
                int y0 = Clamp((int)Math.Round(centres[i].y * g.H) - bh / 2, 0, g.H - bh) & ~1;

                long sy = 0;
                for (int row = y0; row < y0 + bh; row++)
                {
                    var line = y.Slice(row * g.YPitch + x0, bw);
                    for (int col = 0; col < bw; col++) sy += line[col];
                }
                long su = 0, sv = 0;
                int cw = bw / 2, ch = bh / 2;
                for (int row = y0 / 2; row < y0 / 2 + ch; row++)
                {
                    var line = uv.Slice(row * g.CPitch + x0, cw * 2);
                    for (int col = 0; col < cw * 2; col += 2) { su += line[col]; sv += line[col + 1]; }
                }
                double ay = (double)sy / (bw * bh), au = (double)su / (cw * ch), av = (double)sv / (cw * ch);
                if (fullRange) ToRgbFull(ay, au, av, rgb.Slice(i * 3, 3));
                else ToRgb(ay, au, av, rgb.Slice(i * 3, 3));
            }
            return true;
        }

        // BT.601 limited range, the conversion Samsung's own software capture uses
        // (Tizen.TV.System.ContentAnalysis). Near black the chroma of these planes doesn't
        // settle at 128 (124–129 on true black), which shows as a tint on the strip: it is
        // faded out below Y = 40.
        public static void ToRgb(double yv, double u, double v, Span<byte> rgb)
        {
            double c = (yv - 16) * 1.164;
            double d = u - 128, e = v - 128;
            if (yv < 40)
            {
                double f = Math.Max(0, (yv - 16) / 24);
                d *= f * f; e *= f * f;
            }
            rgb[0] = Byte(c + 1.596 * e);
            rgb[1] = Byte(c - 0.392 * d - 0.813 * e);
            rgb[2] = Byte(c + 2.017 * d);
        }

        // BT.601 full range, what the screen capture returns (checked with known red, green and blue
        // patches on an AU9000, #55). No fade near black: a saturated blue has a low Y (≈ 29) and
        // would lose its color, and this capture's chroma on black is not known to drift.
        public static void ToRgbFull(double yv, double u, double v, Span<byte> rgb)
        {
            double d = u - 128, e = v - 128;
            rgb[0] = Byte(yv + 1.402 * e);
            rgb[1] = Byte(yv - 0.344136 * d - 0.714136 * e);
            rgb[2] = Byte(yv + 1.772 * d);
        }

        private static byte Byte(double x) => (byte)Math.Max(0, Math.Min(255, Math.Round(x)));

        private static int Clamp(int val, int min, int max) => val < min ? min : val > max ? max : val;
    }

    // Turns a whole NV12 frame into a PictureFrame (the full frame for HyperHDR, #74): every output
    // pixel is the average of its block of the source, converted like the edge samples
    // (Nv12EdgeSampler.ToRgb / ToRgbFull). Blocks of 4 or more pixels are read at every second row
    // and column: a 960×540 plane gives 6×6 blocks, of which 9 luma samples and 4 chroma pairs are
    // read, so a frame costs ~190 000 reads instead of ~780 000. No unsafe code (the tests build
    // without it).
    static class Nv12Downsampler
    {
        // A width × height picture of the frame in g, or null if the buffers are too small for g or
        // the frame is smaller than the picture.
        public static PictureFrame Downsample(ReadOnlySpan<byte> y, ReadOnlySpan<byte> uv, PlaneGeometry g, bool fullRange,
            int width = PictureFrame.MaxWidth, int height = PictureFrame.MaxHeight)
        {
            if (g.W < width || g.H < height || g.YPitch < g.W || g.CPitch < g.W
                || (long)g.YPitch * g.H > y.Length || (long)g.CPitch * (g.H / 2) > uv.Length)
                return null;

            var rgb = new byte[width * height * 3];
            Span<byte> px = stackalloc byte[3];
            int o = 0;
            for (int oy = 0; oy < height; oy++)
            {
                int y0 = oy * g.H / height, y1 = Math.Max(y0 + 1, (oy + 1) * g.H / height);
                int ys = y1 - y0 >= 4 ? 2 : 1;
                for (int ox = 0; ox < width; ox++)
                {
                    int x0 = ox * g.W / width, x1 = Math.Max(x0 + 1, (ox + 1) * g.W / width);
                    int xs = x1 - x0 >= 4 ? 2 : 1;

                    int sy = 0, n = 0;
                    for (int row = y0; row < y1; row += ys)
                    {
                        int line = row * g.YPitch;
                        for (int col = x0; col < x1; col += xs) { sy += y[line + col]; n++; }
                    }

                    // Chroma: one U, V pair per 2×2 pixels, at the even column of each pair.
                    int su = 0, sv = 0, m = 0;
                    int c0 = y0 / 2, c1 = Math.Max(c0 + 1, (y1 + 1) / 2);
                    int p0 = x0 & ~1, p1 = Math.Max(p0 + 2, (x1 + 1) & ~1);
                    int cs = c1 - c0 >= 2 ? ys : 1, ps = p1 - p0 >= 4 ? 2 * xs : 2;
                    for (int row = c0; row < c1 && row < g.H / 2; row += cs)
                    {
                        int line = row * g.CPitch;
                        for (int col = p0; col + 1 < p1 && col + 1 < g.W; col += ps) { su += uv[line + col]; sv += uv[line + col + 1]; m++; }
                    }
                    if (m == 0) { su = 128; sv = 128; m = 1; }

                    if (fullRange) Nv12EdgeSampler.ToRgbFull((double)sy / n, (double)su / m, (double)sv / m, px);
                    else Nv12EdgeSampler.ToRgb((double)sy / n, (double)su / m, (double)sv / m, px);
                    rgb[o++] = px[0]; rgb[o++] = px[1]; rgb[o++] = px[2];
                }
            }
            return new PictureFrame(width, height, rgb);
        }
    }
}

