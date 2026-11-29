using System;

namespace Service
{
    // How edge samples become LED colors. Ported from the ESP32 firmware this
    // project used to ship (StripLayout.h, ColorPipeline.h), so the strip looks the same now that
    // the TV drives a plain WLED controller:
    //
    //   per frame (~7 fps)   samples → RingSmooth (1-2-1 around the screen) → Saturate (around
    //                        Rec.709 luma) → InterpolateSide (RGB, per side) → strip order →
    //                        OnFrame (picks the path per LED from the change since the last frame)
    //                        → DarkThreshold (hysteresis on the output luma)
    //   per update (~50 Hz)  approach the target in 8.8 fixed point with that path's time constant →
    //                        output LUT (white balance, then gamma)
    //
    // Tizen-independent, so it is unit-tested in CI.
    static class LedPipeline
    {
        public struct Rgb : IEquatable<Rgb>
        {
            public byte R, G, B;
            public Rgb(byte r, byte g, byte b) { R = r; G = g; B = b; }
            public bool Equals(Rgb o) => R == o.R && G == o.G && B == o.B;
            public override bool Equals(object obj) => obj is Rgb o && Equals(o);
            public override int GetHashCode() => R << 16 | G << 8 | B;
            public override string ToString() => $"#{R:x2}{G:x2}{B:x2}";
        }

        // ------------------------------------------------------------------ strip layout

        // Sides in clockwise order. Each side's natural direction (index 0 first) starts at the
        // corner where a clockwise strip would enter it: Top[0] = top-left, Right[0] = top-right,
        // Bottom[0] = bottom-right, Left[0] = bottom-left. startCorner: 0 = top-left,
        // 1 = top-right, 2 = bottom-right, 3 = bottom-left.
        public const int Top = 0, Right = 1, Bottom = 2, Left = 3;

        // Side covered by the s-th segment (0..3) of the strip.
        public static int SideAt(int startCorner, bool clockwise, int s) =>
            clockwise ? (startCorner + s) % 4 : (startCorner + 3 - s) % 4;

        // Walks the strip from its first LED: fn(stripIndex, side, indexWithinSide) per LED.
        public static int ForEach(int startCorner, bool clockwise, int[] counts, Action<int, int, int> fn)
        {
            int idx = 0;
            for (int s = 0; s < 4; s++)
            {
                int side = SideAt(startCorner, clockwise, s);
                int n = counts[side];
                for (int k = 0; k < n; k++) fn(idx++, side, clockwise ? k : n - 1 - k);
            }
            return idx;
        }

        // Where LED i of a side with dstCount LEDs falls between that edge's srcCount samples:
        // blend sample lo into hi by frac/255. The first and last LED sit on the first and last
        // sample (the corners); a single LED takes the middle of the edge.
        public static (int lo, int hi, byte frac) InterpPosition(int i, int dstCount, int srcCount)
        {
            if (srcCount <= 1) return (0, 0, 0);
            float t = dstCount <= 1 ? (srcCount - 1) * 0.5f : (float)i / (dstCount - 1) * (srcCount - 1);
            int lo = Math.Min((int)t, srcCount - 1);
            int hi = lo + 1 < srcCount ? lo + 1 : lo;
            return (lo, hi, (byte)((t - lo) * 255.0f));
        }

        // ------------------------------------------------------------------ constants

        // Per-LED dark threshold on the output luma, with hysteresis (see ColorPipeline.h).
        public const byte DarkOffLuma = 2;
        public const byte DarkOnLuma = 4;

        public const byte LargeChangeLuma = 51;
        public const byte LargeChangeChannel = 96;
        public const int FastTauMs = 40;
        public const int FadeTauMs = 500;
        public const int AlphaOne = 4096;   // Q12: jump to the target

        // ------------------------------------------------------------------ color

        public static byte Luma(byte r, byte g, byte b) => (byte)((54 * r + 183 * g + 19 * b + 128) >> 8);
        public static byte Luma(Rgb c) => Luma(c.R, c.G, c.B);

        public static int SaturationQ8(float s)
        {
            if (!(s > 0.0f)) return 0;
            float q = s * 256.0f + 0.5f;
            return q >= 65535.0f ? 65535 : (int)q;
        }

        // c' = Y + (c − Y)·s per channel, clamped.
        public static Rgb Saturate(Rgb c, int sQ8)
        {
            if (sQ8 == 256) return c;
            int y = Luma(c);
            byte Ch(byte v)
            {
                int d = (v - y) * sQ8;
                int delta = d >= 0 ? (d + 128) / 256 : -((-d + 128) / 256);
                int o = y + delta;
                return (byte)(o < 0 ? 0 : o > 255 ? 255 : o);
            }
            return new Rgb(Ch(c.R), Ch(c.G), Ch(c.B));
        }

        public static byte Lerp8(byte a, byte b, byte frac) => (byte)((a * (255 - frac) + b * frac + 127) / 255);
        public static Rgb Lerp(Rgb a, Rgb b, byte frac) => new Rgb(Lerp8(a.R, b.R, frac), Lerp8(a.G, b.G, frac), Lerp8(a.B, b.B, frac));

        // ------------------------------------------------------------------ frame

        // 1-2-1 smoothing around the screen ring, wrapping from the last sample to the first.
        public static void RingSmooth(Rgb[] input, Rgb[] output, int n)
        {
            if (n < 3) { Array.Copy(input, output, n); return; }
            for (int i = 0; i < n; i++)
            {
                var p = input[i == 0 ? n - 1 : i - 1];
                var c = input[i];
                var q = input[i + 1 == n ? 0 : i + 1];
                output[i] = new Rgb((byte)((p.R + 2 * c.R + q.R + 2) >> 2),
                                    (byte)((p.G + 2 * c.G + q.G + 2) >> 2),
                                    (byte)((p.B + 2 * c.B + q.B + 2) >> 2));
            }
        }

        public static byte AverageLuma(Rgb[] s, int n)
        {
            if (n == 0) return 0;
            int sum = 0;
            for (int i = 0; i < n; i++) sum += Luma(s[i]);
            return (byte)((sum + n / 2) / n);
        }

        // Spreads one side's srcCount samples (from src[srcOffset]) over dstCount LEDs.
        public static void InterpolateSide(Rgb[] src, int srcOffset, int srcCount, Rgb[] dst, int dstCount)
        {
            for (int i = 0; i < dstCount; i++)
            {
                var c = new Rgb();
                if (srcCount > 0)
                {
                    var (lo, hi, frac) = InterpPosition(i, dstCount, srcCount);
                    c = lo == hi ? src[srcOffset + lo] : Lerp(src[srcOffset + lo], src[srcOffset + hi], frac);
                }
                dst[i] = c;
            }
        }

        // ------------------------------------------------------------------ output

        // White balance then gamma, one table per channel: r[v] = gamma[v · wbR / 255].
        public sealed class OutputLut
        {
            public readonly byte[] R = new byte[256], G = new byte[256], B = new byte[256];
            // The same, unrounded (0–255 with decimals): the TV applies brightness and boost to
            // these and rounds once at the end, so a boosted dark color keeps its fine steps.
            public readonly float[] RF = new float[256], GF = new float[256], BF = new float[256];

            public OutputLut(float gamma, byte wbR, byte wbG, byte wbB)
            {
                for (int v = 0; v < 256; v++)
                {
                    RF[v] = (float)(Math.Pow(v * wbR / 255.0 / 255.0, gamma) * 255.0);
                    GF[v] = (float)(Math.Pow(v * wbG / 255.0 / 255.0, gamma) * 255.0);
                    BF[v] = (float)(Math.Pow(v * wbB / 255.0 / 255.0, gamma) * 255.0);
                }
                var g = new byte[256];
                for (int v = 0; v < 256; v++) g[v] = (byte)(Math.Pow(v / 255.0, gamma) * 255.0 + 0.5);
                for (int v = 0; v < 256; v++)
                {
                    R[v] = g[wbR == 255 ? v : v * wbR / 255];
                    G[v] = g[wbG == 255 ? v : v * wbG / 255];
                    B[v] = g[wbB == 255 ? v : v * wbB / 255];
                }
            }

            public Rgb Apply(Rgb c) => new Rgb(R[c.R], G[c.G], B[c.B]);
        }

        // ------------------------------------------------------------------ per LED

        public enum Path : byte { Slow = 0, Rise = 1, Fast = 2, Fade = 3 }

        public struct LedState
        {
            public int R, G, B;   // shown color × 256
            public Rgb Prev;      // last frame's target, before the dark threshold
            public bool Lit;
            public Path Path;
            public float VR, VG, VB;  // spring velocity (HyperHDR style), 8-bit units per second
            public float TR, TG, TB;  // spring target after the smoothing factor
        }

        // ------------------------------------------------------------------ HyperHDR style
        // HyperHDR's "hybrid physics with inertia (RGB)" interpolator: a damped spring per
        // channel, acc = stiffness·(target − pos) − damping·vel. Each new frame's target is
        // first blended toward the previous one by the smoothing factor. Values match the
        // user's HyperHDR: stiffness 150, damping 26, smoothing factor 0.3.
        public const float SpringStiffness = 150f, SpringDamping = 26f, SpringFactor = 0.3f;

        public static void SpringFrame(ref LedState s, Rgb target)
        {
            float f = SpringFactor;
            s.TR = s.TR * f + target.R * (1 - f);
            s.TG = s.TG * f + target.G * (1 - f);
            s.TB = s.TB * f + target.B * (1 - f);
        }

        static void SpringChannel(ref int v, ref float vel, float target, float dt, float k, float d)
        {
            float pos = v / 256f, diff = target - pos;
            if (Math.Abs(diff) < 0.05f && Math.Abs(vel) < 0.5f) { v = (int)(target * 256f + 0.5f); vel = 0; return; }
            vel += (k * diff - d * vel) * dt;
            pos += vel * dt;
            if (pos < 0) { pos = 0; vel = 0; } else if (pos > 255) { pos = 255; vel = 0; }
            v = (int)(pos * 256f + 0.5f);
        }

        // One spring step; dt is capped at 100 ms as in HyperHDR. The fade in/out still uses
        // the exponential fade. slow (the Dampening slider, ≥ 1) stretches the spring's time by
        // that factor and keeps its damping ratio, so it still settles without overshooting.
        public static void SpringStep(ref LedState s, int dtMs, in Alphas a, float slow = 1f)
        {
            float m = Math.Max(1f, slow), k = SpringStiffness / (m * m), d = SpringDamping / m;
            if (s.Path == Path.Fade)
            {
                Step(ref s, new Rgb(ClampByte(s.TR), ClampByte(s.TG), ClampByte(s.TB)), a);
                s.VR = s.VG = s.VB = 0;
                return;
            }
            float left = Math.Min(dtMs, 100) / 1000f;
            while (left > 0)   // sub-steps of at most 5 ms keep the spring stable
            {
                float dt = Math.Min(left, 0.005f);
                SpringChannel(ref s.R, ref s.VR, s.TR, dt, k, d);
                SpringChannel(ref s.G, ref s.VG, s.TG, dt, k, d);
                SpringChannel(ref s.B, ref s.VB, s.TB, dt, k, d);
                left -= dt;
            }
        }

        static byte ClampByte(float v) => (byte)(v <= 0 ? 0 : v >= 255 ? 255 : (int)(v + 0.5f));

        public static Rgb Shown(in LedState s) =>
            new Rgb((byte)((s.R + 128) >> 8), (byte)((s.G + 128) >> 8), (byte)((s.B + 128) >> 8));

        public static bool NextLit(bool lit, byte outLuma) => lit ? outLuma >= DarkOffLuma : outLuma > DarkOnLuma;

        // TV (WLED) cut-off, tested on the brightest channel of what is finally sent (after gamma,
        // white balance, brightness and boost): an LED goes dark below threshold and lights again
        // at threshold + 2, so a level right at the edge doesn't flicker. 0 = never cut.
        public static bool NextLitAt(bool lit, byte outMax, int threshold) =>
            threshold <= 0 || (lit ? outMax >= threshold : outMax >= threshold + 2);

        public static void DarkThresholdAt(ref LedState s, ref Rgb target, byte outMax, int threshold)
        {
            s.Lit = NextLitAt(s.Lit, outMax, threshold);
            if (!s.Lit) target = new Rgb();
        }

        public static void DarkThreshold(ref LedState s, ref Rgb target, byte outLuma)
        {
            s.Lit = NextLit(s.Lit, outLuma);
            if (!s.Lit) target = new Rgb();
        }

        static bool LargeLumaChange(int from, int to) => Math.Abs(from - to) > LargeChangeLuma;

        public static bool LargeChange(Rgb from, Rgb to) =>
            LargeLumaChange(Luma(from), Luma(to)) || Math.Abs(from.R - to.R) > LargeChangeChannel
            || Math.Abs(from.G - to.G) > LargeChangeChannel || Math.Abs(from.B - to.B) > LargeChangeChannel;

        public static bool SceneCut(byte prevAverageLuma, byte averageLuma) => LargeLumaChange(prevAverageLuma, averageLuma);

        public static void OnFrame(ref LedState s, Rgb target, bool cut, bool fadeIn)
        {
            s.Path = fadeIn ? Path.Fade
                : cut ? Path.Fast
                : !LargeChange(s.Prev, target) ? Path.Slow
                : Luma(target) < Luma(s.Prev) ? Path.Fast
                : Path.Rise;
            s.Prev = target;
        }

        // 1 − e^(−dt/τ) in Q12, at least 1; tau 0 = jump.
        public static int AlphaQ12(int dtMs, int tauMs)
        {
            if (tauMs <= 0) return AlphaOne;
            double a = 1.0 - Math.Exp(-(double)dtMs / tauMs);
            int q = (int)(a * AlphaOne + 0.5);
            return q < 1 ? 1 : q > AlphaOne ? AlphaOne : q;
        }

        // One channel one step toward target (8-bit) by alpha (Q12), never overshooting.
        public static int Approach(int v, byte target, int alpha)
        {
            int t = target << 8;
            int d = t - v;
            if (d == 0) return v;
            int step = d > 0 ? (d * alpha + 2048) >> 12 : -(((-d) * alpha + 2048) >> 12);
            return step == 0 ? t : v + step;
        }

        public struct Alphas { public int Slow, Rise, Fast, Fade; }

        // damping (TV only, 1–5): stretches every time constant, the quick paths for big
        // changes and scene cuts included, so the LEDs change more calmly. 1 = as the firmware.
        public static Alphas ComputeAlphas(int dtMs, int smoothingMs, float damping = 1f)
        {
            float k = Math.Max(1f, damping);
            int slow = AlphaQ12(dtMs, (int)(smoothingMs * k));
            int half = smoothingMs / 2;
            int rise = AlphaQ12(dtMs, (int)((half > FastTauMs ? half : FastTauMs) * k));
            int fast = AlphaQ12(dtMs, (int)(FastTauMs * k));
            int fade = AlphaQ12(dtMs, FadeTauMs);
            return new Alphas { Slow = slow, Rise = Math.Max(rise, slow), Fast = Math.Max(fast, slow), Fade = Math.Min(fade, slow) };
        }

        public static void Step(ref LedState s, Rgb target, in Alphas a)
        {
            int k = s.Path == Path.Fast ? a.Fast : s.Path == Path.Rise ? a.Rise : s.Path == Path.Fade ? a.Fade : a.Slow;
            s.R = Approach(s.R, target.R, k);
            s.G = Approach(s.G, target.G, k);
            s.B = Approach(s.B, target.B, k);
        }
    }
}
