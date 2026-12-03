// Tests for the video-plane capture: NV12 sampling, the capture loop's handling of the
// library's codes, and CaptureRouter's choice between the hardware capture and the video plane.
using System;
using System.Collections.Generic;
using System.Threading;

namespace Service
{
    static partial class Program
    {
        private static void VideoPlaneTests()
        {
            CentresTests();
            ToRgbTests();
            ResolveTests();
            SampleTests();
            VideoPlaneLoopTests();
            RouterTests();
            BackendModeTests();
        }

        // The video plane samples the spots Capture.Run measures (its formulas, copied here).
        private static void CentresTests()
        {
            const int fullW = 3840, fullH = 2160, capt = 16, h = 4, v = 3;
            int insetX = Config.EdgeInsetSidePx, insetY = Config.EdgeInsetTopBottomPx;
            var ppi = new List<(int x, int y)>();
            for (int i = 0; i < h; i++) ppi.Add(((i * fullW / h) + (fullW / h / 2) - capt / 2, insetY));
            for (int i = 0; i < v; i++) ppi.Add((fullW - capt - insetX, (i * fullH / v) + (fullH / v / 2) - capt / 2));
            for (int i = 0; i < h; i++) ppi.Add((((h - 1 - i) * fullW / h) + (fullW / h / 2) - capt / 2, fullH - capt - insetY));
            for (int i = 0; i < v; i++) ppi.Add((insetX, ((v - 1 - i) * fullH / v) + (fullH / v / 2) - capt / 2));

            var c = Nv12EdgeSampler.Centres(h, v);
            bool same = c.Length == ppi.Count;
            for (int i = 0; same && i < c.Length; i++)
                same = Math.Abs(c[i].x * fullW - (ppi[i].x + capt / 2)) <= 1 && Math.Abs(c[i].y * fullH - (ppi[i].y + capt / 2)) <= 1;
            Check(same, "video-plane sample centres = Capture.Run's block centres (within 1 px of 3840×2160)");
        }

        private static byte[] Rgb(double y, double u, double v)
        {
            var o = new byte[3];
            Nv12EdgeSampler.ToRgb(y, u, v, o);
            return o;
        }

        private static bool Near(byte[] a, int r, int g, int b, int tol) =>
            Math.Abs(a[0] - r) <= tol && Math.Abs(a[1] - g) <= tol && Math.Abs(a[2] - b) <= tol;

        private static void ToRgbTests()
        {
            Check(Near(Rgb(235, 128, 128), 255, 255, 255, 1), "BT.601 limited: Y 235 is white");
            Check(Near(Rgb(16, 128, 128), 0, 0, 0, 0), "BT.601 limited: Y 16 is black");
            Check(Near(Rgb(81, 90, 240), 255, 0, 0, 3), "BT.601 limited: (81, 90, 240) is red");
            Check(Near(Rgb(145, 54, 34), 0, 255, 0, 3), "BT.601 limited: (145, 54, 34) is green");
            Check(Near(Rgb(41, 240, 110), 0, 0, 255, 3), "BT.601 limited: (41, 240, 110) is blue");
            var nearBlack = Rgb(20, 124, 129);
            Check(Math.Max(nearBlack[0], Math.Max(nearBlack[1], nearBlack[2])) - Math.Min(nearBlack[0], Math.Min(nearBlack[1], nearBlack[2])) <= 1,
                "near black the chroma offset of these planes (U 124, V 129) doesn't tint the color");
        }

        private static void ResolveTests()
        {
            int lw = 0, lh = 0;
            const int big = 518400;
            Check(!Nv12EdgeSampler.TryResolve(0, 0, 0, 0, big, big, ref lw, ref lh, out _), "0×0 before any known size: not readable");
            Check(Nv12EdgeSampler.TryResolve(960, 540, 960, 960, big, big, ref lw, ref lh, out var g) && g.W == 960 && g.H == 540 && g.YPitch == 960,
                "960×540 pitch 960 is read as is");
            Check(Nv12EdgeSampler.TryResolve(0, 0, 0, 0, big, big, ref lw, ref lh, out g) && g.W == 960 && g.H == 540 && g.YPitch == 960 && g.CPitch == 960,
                "0×0 after a known size: the last size (TVs that report 0×0 every other call)");
            Check(Nv12EdgeSampler.TryResolve(864, 480, 0, 1024, big, big, ref lw, ref lh, out g) && g.YPitch == 864 && g.CPitch == 1024,
                "a pitch under the width (not reported) is the width; a wider one that fits is used");
            Check(!Nv12EdgeSampler.TryResolve(864, 480, 4096, 864, big, big, ref lw, ref lh, out _), "a pitch that doesn't fit the buffer is refused");
            Check(!Nv12EdgeSampler.TryResolve(1920, 1080, 1920, 1920, big, big, ref lw, ref lh, out _), "a size larger than 960×540 is refused");
            Check(!Nv12EdgeSampler.TryResolve(32, 540, 32, 32, big, big, ref lw, ref lh, out _), "a width under 64 is refused");
            Check(!Nv12EdgeSampler.TryResolve(960, 540, 960, 960, 960 * 539, big, ref lw, ref lh, out _), "a frame larger than the Y buffer is refused");
            Check(Nv12EdgeSampler.TryResolve(959, 539, 959, 959, big, big, ref lw, ref lh, out g) && g.W == 958 && g.H == 538,
                "odd sizes are rounded down to even (NV12 chroma covers 2×2)");
        }

        // A 960×540 NV12 plane: luma rises left to right (16 → 216), neutral chroma; padding bytes
        // (pitch > width) hold 255 so reading them shows.
        private static (byte[] y, byte[] uv) Plane(int w, int h, int pitch)
        {
            var y = new byte[pitch * h];
            var uv = new byte[pitch * h / 2];
            for (int r = 0; r < h; r++)
                for (int x = 0; x < pitch; x++)
                    y[r * pitch + x] = x < w ? (byte)(16 + x * 200 / w) : (byte)255;
            for (int r = 0; r < h / 2; r++)
                for (int x = 0; x < pitch; x++)
                    uv[r * pitch + x] = x < w ? (byte)128 : (byte)255;
            return (y, uv);
        }

        private static void SampleTests()
        {
            const int h = 4, v = 3, w = 960, hh = 540;
            var (y, uv) = Plane(w, hh, w);
            var rgb = new byte[2 * (h + v) * 3];
            Check(Nv12EdgeSampler.Sample(y, uv, new PlaneGeometry(w, hh, w, w), h, v, rgb), "a 960×540 plane is sampled");
            var f = new EdgeFrame(h, v, rgb);

            bool grey = true;
            for (int i = 0; i < 14; i++) grey &= rgb[i * 3] == rgb[i * 3 + 1] && rgb[i * 3 + 1] == rgb[i * 3 + 2];
            Check(grey, "neutral chroma gives grey samples");
            bool topRises = true, bottomFalls = true;
            for (int i = 1; i < h; i++)
            {
                topRises &= f.Rgb[f.TopOffset + i * 3] > f.Rgb[f.TopOffset + (i - 1) * 3];
                bottomFalls &= f.Rgb[f.BottomOffset + i * 3] < f.Rgb[f.BottomOffset + (i - 1) * 3];
            }
            Check(topRises, "top samples run left → right");
            Check(bottomFalls, "bottom samples run right → left");
            bool rightBright = true, leftDark = true;
            for (int i = 0; i < v; i++)
            {
                rightBright &= f.Rgb[f.RightOffset + i * 3] > 200;
                leftDark &= f.Rgb[f.LeftOffset + i * 3] < 30;
            }
            Check(rightBright && leftDark, "right samples come from the right edge, left ones from the left edge");

            var (yp, uvp) = Plane(w, hh, 1024);
            var rgbPitch = new byte[rgb.Length];
            Check(Nv12EdgeSampler.Sample(yp, uvp, new PlaneGeometry(w, hh, 1024, 1024), h, v, rgbPitch)
                  && rgbPitch.AsSpan().SequenceEqual(rgb), "a pitch wider than the width gives the same samples (padding isn't read)");

            var untouched = new byte[rgb.Length];
            Check(!Nv12EdgeSampler.Sample(new byte[100], uv, new PlaneGeometry(w, hh, w, w), h, v, untouched)
                  && untouched.AsSpan().IndexOfAnyExcept((byte)0) < 0, "buffers smaller than the geometry: not sampled");

            // A red right edge on a grey plane: only the right samples turn red.
            var (yr, uvr) = Plane(w, hh, w);
            for (int r = 0; r < hh; r++)
                for (int x = w * 7 / 8; x < w; x++)
                {
                    yr[r * w + x] = 81;
                    if (r < hh / 2) { uvr[r * w + (x & ~1)] = 90; uvr[r * w + (x & ~1) + 1] = 240; }
                }
            var rgbRed = new byte[rgb.Length];
            Nv12EdgeSampler.Sample(yr, uvr, new PlaneGeometry(w, hh, w, w), h, v, rgbRed);
            var fr = new EdgeFrame(h, v, rgbRed);
            bool rightRed = true;
            for (int i = 0; i < v; i++) rightRed &= Near(new[] { fr.Rgb[fr.RightOffset + i * 3], fr.Rgb[fr.RightOffset + i * 3 + 1], fr.Rgb[fr.RightOffset + i * 3 + 2] }, 255, 0, 0, 4);
            bool leftNotRed = fr.Rgb[fr.LeftOffset] < 30;
            Check(rightRed && leftNotRed, "a red right edge lights the right samples red, not the left ones");
        }

        // Answers a scripted list of codes; the last one repeats. Cancels the token after `cancelAfter` calls.
        private sealed class FakePlane : IVideoPlaneSource
        {
            private readonly int[] _codes;
            private readonly (int w, int h) _size;
            private readonly byte[] _y, _c;
            private readonly CancellationTokenSource _cts;
            private readonly int _cancelAfter;
            public int Calls;

            public FakePlane(int[] codes, (int w, int h) size, CancellationTokenSource cts, int cancelAfter)
            {
                _codes = codes; _size = size; _cts = cts; _cancelAfter = cancelAfter;
                (_y, _c) = Plane(960, 540, 960);
            }

            public ReadOnlySpan<byte> Y => _y;
            public ReadOnlySpan<byte> C => _c;

            public int Capture(out int retW, out int retH, out int retYPitch, out int retCPitch)
            {
                int rc = _codes[Math.Min(Calls, _codes.Length - 1)];
                Calls++;
                if (Calls >= _cancelAfter) _cts.Cancel();
                retW = _size.w; retH = _size.h; retYPitch = _size.w; retCPitch = _size.w;
                return rc;
            }
        }

        private static readonly VideoPlaneCapture.Timing Fast = new VideoPlaneCapture.Timing { FrameMs = 0, IdleMs = 0, BlankAfterMs = 0, MaxErrors = 5 };

        private static (bool clean, CaptureStatus status, List<EdgeFrame> frames, FakePlane plane) RunPlane(int[] codes, (int, int) size, int cancelAfter, VideoPlaneCapture.Timing timing = null)
        {
            var cts = new CancellationTokenSource();
            var plane = new FakePlane(codes, size, cts, cancelAfter);
            var status = new CaptureStatus();
            var frames = new List<EdgeFrame>();
            bool clean = VideoPlaneCapture.Run(plane, 4, 3, frames.Add, (e, d) => { }, status, cts.Token, timing ?? Fast);
            return (clean, status, frames, plane);
        }

        private static bool IsBlack(EdgeFrame f) => f.Rgb.AsSpan().IndexOfAnyExcept((byte)0) < 0;

        private static void VideoPlaneLoopTests()
        {
            var r = RunPlane(new[] { 0, 0, 0 }, (960, 540), 3);
            Check(r.clean && r.frames.Count == 3 && !IsBlack(r.frames[0]), "rc 0: every call gives a frame; a cancelled token is a clean stop");
            Check(ReferenceEquals(r.frames[0], r.frames[2]), "an unchanged picture hands out the same frame (outputs may keep it)");
            Check(StatusJson.Build(r.status.WriteJson).Contains("\"state\":\"running\""), "frames set the state running");

            r = RunPlane(new[] { 0, -1, -1 }, (960, 540), 3);
            Check(r.clean && r.frames.Count == 3 && !IsBlack(r.frames[0]) && IsBlack(r.frames[1]) && IsBlack(r.frames[2]),
                "rc -1 (no picture): the strip goes dark, it isn't a failure");

            r = RunPlane(new[] { 0, -1 }, (960, 540), 4, new VideoPlaneCapture.Timing { FrameMs = 0, IdleMs = 0, BlankAfterMs = 60_000, MaxErrors = 5 });
            Check(r.clean && r.frames.Count == 1, "rc -1 for less than BlankAfterMs keeps the last picture (short gaps during playback)");

            r = RunPlane(new[] { -1 }, (960, 540), 50);
            Check(r.clean && r.plane.Calls == 50, "rc -1 for a long time (a menu) never fails the run");

            r = RunPlane(new[] { -4 }, (960, 540), 20);
            Check(r.clean && r.frames.Count > 0 && IsBlack(r.frames[r.frames.Count - 1]), "rc -4 (protected video): dark, not a failure");

            r = RunPlane(new[] { -95 }, (960, 540), 100);
            Check(!r.clean && r.status.Failure == CaptureFailure.Library && r.plane.Calls == 1, "rc -95: fails at once as Library (the implementation isn't loaded)");

            r = RunPlane(new[] { -7 }, (960, 540), 100);
            Check(!r.clean && r.status.Failure == CaptureFailure.Hardware && r.plane.Calls == 5, "MaxErrors other errors in a row fail the run as Hardware");

            r = RunPlane(new[] { -7, -7, -7, -7, 0, -7, -7, -7, -7, 0 }, (960, 540), 10);
            Check(r.clean, "a frame resets the error count");

            r = RunPlane(new[] { 0 }, (2000, 2000), 100);
            Check(!r.clean && r.status.Failure == CaptureFailure.Hardware && r.plane.Calls == 5 && r.frames.TrueForAll(IsBlack),
                "rc 0 with a size that can't be read: never read, the strip stays dark, and MaxErrors of them fail the run");
        }

        private static void RouterTests()
        {
            CaptureRouter Router(CaptureBackend mode, CaptureStatus status, CaptureFailure ppiFailure, List<string> calls) =>
                new CaptureRouter(mode,
                    token => { calls.Add("ppi"); if (ppiFailure == CaptureFailure.None) return true; status.Failed(ppiFailure, "x"); return false; },
                    token => { calls.Add("plane"); return true; },
                    status, (e, d) => { });

            var calls = new List<string>();
            var status = new CaptureStatus();
            var router = Router(CaptureBackend.Auto, status, CaptureFailure.Symbols, calls);
            router.Run(CancellationToken.None);
            router.Run(CancellationToken.None);
            Check(string.Join(",", calls) == "ppi,plane,plane", "auto: no hardware capture (symbols) → the video plane at once, and on every later run");
            Check(StatusJson.Build(status.WriteJson).Contains("\"backend\":\"videoPlane\""), "status says backend videoPlane");
            Check(StatusJson.Build(status.WriteJson).Contains("\"failedAttempts\":0") && status.Failure == CaptureFailure.None,
                "falling back to the video plane is not a failed start");

            calls.Clear();
            router = Router(CaptureBackend.Auto, new CaptureStatus(), CaptureFailure.Library, calls);
            router.Run(CancellationToken.None);
            Check(string.Join(",", calls) == "ppi,plane", "auto: no capture library → the video plane");

            calls.Clear();
            status = new CaptureStatus();
            router = Router(CaptureBackend.Auto, status, CaptureFailure.Hardware, calls);
            bool clean = router.Run(CancellationToken.None);
            router.Run(CancellationToken.None);
            router.Run(CancellationToken.None);
            Check(!clean && string.Join(",", calls) == "ppi,ppi,ppi", "auto: a Hardware failure (not ready after boot) stays on the hardware capture");
            Check(StatusJson.Build(status.WriteJson).Contains("\"backend\":\"ppi\""), "status says backend ppi");

            calls.Clear();
            router = Router(CaptureBackend.Auto, new CaptureStatus(), CaptureFailure.None, calls);
            router.Run(CancellationToken.None);
            Check(string.Join(",", calls) == "ppi", "auto: a working hardware capture never touches the video plane");

            calls.Clear();
            router = Router(CaptureBackend.Ppi, new CaptureStatus(), CaptureFailure.Symbols, calls);
            router.Run(CancellationToken.None);
            router.Run(CancellationToken.None);
            Check(string.Join(",", calls) == "ppi,ppi", "ppi: never the video plane, even without hardware capture");

            calls.Clear();
            router = Router(CaptureBackend.VideoPlane, new CaptureStatus(), CaptureFailure.None, calls);
            router.Run(CancellationToken.None);
            Check(string.Join(",", calls) == "plane", "videoPlane: only the video plane");

            var none = new CaptureStatus();
            Check(!StatusJson.Build(none.WriteJson).Contains("backend"), "no backend in the status before the first run");
        }

        private static void BackendModeTests()
        {
            var warnings = new List<string>();
            Check(CaptureRouter.ParseMode(@"{ ""esp32"": { ""enabled"": true } }", warnings) == CaptureBackend.Auto && warnings.Count == 0, "captureBackend missing: auto");
            Check(CaptureRouter.ParseMode("// c\n{ \"captureBackend\": \"videoPlane\", }", warnings) == CaptureBackend.VideoPlane, "captureBackend videoPlane (comments, trailing comma)");
            Check(CaptureRouter.ParseMode(@"{ ""captureBackend"": ""ppi"" }", warnings) == CaptureBackend.Ppi, "captureBackend ppi");
            Check(CaptureRouter.ParseMode(@"{ ""captureBackend"": ""fast"" }", warnings) == CaptureBackend.Auto && warnings.Count == 1, "unknown captureBackend: auto with a warning");
            Check(CaptureRouter.ParseMode("not json", new List<string>()) == CaptureBackend.Auto, "broken file: auto");
            Check(OutputConfig.Parse(@"{ ""captureBackend"": ""videoPlane"", ""esp32"": { ""enabled"": true } }").Warnings.Count == 0,
                "the output config ignores captureBackend (older services read the same file)");
        }
    }
}
