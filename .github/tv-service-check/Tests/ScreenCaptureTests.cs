// Tests for the screen capture (secvideo_api_capture_screen, #55): its full-range colors, what its
// codes mean in the software-capture loop, the crash guard, and when CaptureSources runs it.
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Service
{
    static partial class Program
    {
        private static void ScreenCaptureTests()
        {
            FullRangeTests();
            ScreenCodeTests();
            CrashGuardTests();
            ScreenSourcesTests();
        }

        private static byte[] RgbFull(int y, int u, int v)
        {
            var o = new byte[3];
            Nv12EdgeSampler.ToRgbFull(y, u, v, o);
            return o;
        }

        private static void FullRangeTests()
        {
            Check(Dist(RgbFull(0, 128, 128), new byte[] { 0, 0, 0 }) == 0 && Dist(RgbFull(255, 128, 128), new byte[] { 255, 255, 255 }) == 0,
                "full range: black and white");
            // Patches the AU9000 returned for known red and blue (#55).
            Check(Dist(RgbFull(38, 106, 193), new byte[] { 129, 0, 0 }) <= 2, "full range: the AU9000's red patch (U, V order)");
            Check(Dist(RgbFull(14, 192, 117), new byte[] { 0, 0, 128 }) <= 2, "full range: the AU9000's dark blue keeps its color (no fade near black)");

            // A 320×180 frame in four quadrants (#55's fixture): red, green / blue, grey.
            const int w = 320, hh = 180;
            var y = new byte[w * hh];
            var uv = new byte[w * hh / 2];
            byte[] ys = { 38, 72, 14, 115 }, us = { 106, 87, 192, 128 }, vs = { 193, 76, 117, 130 };
            for (int row = 0; row < hh; row++)
                for (int col = 0; col < w; col++) y[row * w + col] = ys[(row < hh / 2 ? 0 : 2) + (col < w / 2 ? 0 : 1)];
            for (int row = 0; row < hh / 2; row++)
                for (int col = 0; col < w; col += 2)
                {
                    int q = (row < hh / 4 ? 0 : 2) + (col < w / 2 ? 0 : 1);
                    uv[row * w + col] = us[q]; uv[row * w + col + 1] = vs[q];
                }
            int lastW = 0, lastH = 0;
            Check(Nv12EdgeSampler.TryResolve(w, hh, w, w, y.Length, uv.Length, ref lastW, ref lastH, out var g), "a 320×180 screen frame is readable");
            var rgb = new byte[2 * (4 + 3) * 3];
            Check(Nv12EdgeSampler.Sample(y, uv, g, 4, 3, rgb, fullRange: true), "a 320×180 screen frame is sampled");
            var frame = new EdgeFrame(4, 3, rgb);
            var red = new byte[] { 129, 0, 0 };
            var blue = new byte[] { 0, 0, 128 };
            Check(Dist(Sample(frame, frame.TopOffset, 0), red) <= 2 && Dist(Sample(frame, frame.BottomOffset, 3), blue) <= 2
                  && Dist(Sample(frame, frame.LeftOffset, 0), blue) <= 2 && Dist(Sample(frame, frame.LeftOffset, 2), red) <= 2,
                "screen frame edges: top L→R, bottom R→L, left B→T");
            Check(Sample(frame, frame.TopOffset, 3)[1] > 120 && Sample(frame, frame.RightOffset, 0)[1] > 120
                  && Sample(frame, frame.BottomOffset, 0)[0] > 110 && Sample(frame, frame.RightOffset, 2)[0] > 110,
                "screen frame edges: right T→B, the grey bottom-right");

            var limited = new byte[rgb.Length];
            Nv12EdgeSampler.Sample(y, uv, g, 4, 3, limited);
            Check(Sample(new EdgeFrame(4, 3, limited), frame.LeftOffset, 0)[2] < 100, "video range would dim that blue: the range matters");
        }

        private static void ScreenCodeTests()
        {
            Check(VideoPlaneCapture.ScreenMeaning(0) == PlaneCode.Frame && VideoPlaneCapture.ScreenMeaning(-1) == PlaneCode.Error
                  && VideoPlaneCapture.ScreenMeaning(-4) == PlaneCode.Protected
                  && VideoPlaneCapture.ScreenMeaning(VideoPlaneCapture.ScreenFormatBase + 3) == PlaneCode.NoPicture
                  && VideoPlaneCapture.ScreenMeaning(VideoPlaneCapture.ScreenFormatBase + 1) == PlaneCode.Error
                  && VideoPlaneCapture.ScreenMeaning(VideoPlaneCapture.ScreenOutsideBuffers) == PlaneCode.Unusable
                  && VideoPlaneCapture.ScreenMeaning(-95) == PlaneCode.Error,
                "screen codes: 0 frame, -4 protected, format 3 no signal, guard band unusable, the rest errors (-1 too)");

            var r = RunPlane(new[] { 0, 0, 0 }, (320, 180), 3, screen: true);
            Check(r.clean && r.frames.Count == 3 && !IsBlack(r.frames[0]), "screen: frames go out");

            r = RunPlane(new[] { -1 }, (320, 180), 100, screen: true);
            Check(!r.clean && r.status.Failure == CaptureFailure.Hardware && r.plane.Calls == 5,
                "screen: -1 is an error (not \"no picture\"), so a wrong structure fails the run instead of a dark strip forever");

            r = RunPlane(new[] { -1 }, (320, 180), 10, new VideoPlaneCapture.Timing { FrameMs = 0, IdleMs = 0, BlankAfterMs = 0, MaxErrors = 1000 }, screen: true);
            var e = System.Text.Json.JsonDocument.Parse(StatusJson.Build(r.status.WriteJson)).RootElement;
            Check(r.clean && e.GetProperty("lastBadRet").GetInt32() == -1001,
                "screen: its -1 error reads -1001 in the status, so the launcher doesn't show \"no picture\"");

            r = RunPlane(new[] { VideoPlaneCapture.ScreenOdd }, (320, 180), 100, screen: true);
            Check(!r.clean && r.status.Failure == CaptureFailure.Hardware, "screen: an odd return or format is an error");

            r = RunPlane(new[] { VideoPlaneCapture.ScreenFormatBase + 3 }, (320, 180), 20, screen: true);
            var j = System.Text.Json.JsonDocument.Parse(StatusJson.Build(r.status.WriteJson)).RootElement;
            Check(r.clean && r.frames.Count > 0 && IsBlack(r.frames[r.frames.Count - 1]) && j.GetProperty("lastBadRet").GetInt32() == VideoPlaneCapture.NoPicture,
                "screen: no signal is no picture (dark, not a failure), reported as -1 for the launcher");

            r = RunPlane(new[] { -4 }, (320, 180), 20, screen: true);
            j = System.Text.Json.JsonDocument.Parse(StatusJson.Build(r.status.WriteJson)).RootElement;
            Check(r.clean && j.GetProperty("lastBadRet").GetInt32() == VideoPlaneCapture.Protected, "screen: -4 is protected video, dark, not a failure");

            r = RunPlane(new[] { VideoPlaneCapture.ScreenFormatBase + 1 }, (320, 180), 100, screen: true);
            Check(!r.clean && r.status.Failure == CaptureFailure.Hardware, "screen: a 4:2:2 frame can't be read: an error");

            r = RunPlane(new[] { 0, VideoPlaneCapture.ScreenOutsideBuffers, 0 }, (320, 180), 100, screen: true);
            Check(!r.clean && r.status.Failure == CaptureFailure.Library && r.plane.Calls == 2,
                "screen: a write into a guard band ends it at once, as Library (never retried)");
        }

        private static void CrashGuardTests()
        {
            string dir = Path.Combine(Path.GetTempPath(), "crashguard-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string path = Path.Combine(dir, Config.ScreenCaptureGuardFile);
                var guard = new CrashGuard(path, "1.5.0");
                Check(guard.Blocked() == null, "crash guard: nothing recorded, not blocked");

                // Each "new CrashGuard" is the next start of the service; an Arm without Disarm is a
                // process that died inside the step.
                new CrashGuard(path, "1.5.0").Arm();
                new CrashGuard(path, "1.5.0").Arm();
                Check(new CrashGuard(path, "1.5.0").Blocked() == null, "crash guard: two starts that didn't finish (the TV switched off) don't block");

                var next = new CrashGuard(path, "1.5.0");
                next.Arm();
                next.Disarm();
                next.Arm();
                next.Disarm();
                Check(File.ReadAllText(path) == "1.5.0 2", "crash guard: steps that end normally neither count nor erase the earlier strikes");
                new CrashGuard(path, "1.5.0").Arm();
                Check(new CrashGuard(path, "1.5.0").Blocked() != null, "crash guard: three in a row block it");
                Check(new CrashGuard(path, "1.5.1").Blocked() == null, "crash guard: a new app version tries again");
                Check(new CrashGuard(path, null).Blocked() == null, "crash guard: an unknown app version never blocks (it could never lift)");

                guard.Clear();
                Check(guard.Blocked() == null && !File.Exists(path), "crash guard: cleared once it proved safe");

                guard.Arm();
                guard.Disarm();
                Check(!File.Exists(path), "crash guard: a step that ends normally from zero leaves nothing behind");

                guard.Violation();
                Check(new CrashGuard(path, "1.5.0").Blocked() == "it wrote outside its buffers", "crash guard: a guard-band write blocks at once");

                File.WriteAllText(path, "garbage");
                Check(guard.Blocked() == null, "crash guard: an unreadable file blocks nothing");

                var nowhere = new CrashGuard(Path.Combine(dir, "missing", "dir", "guard"), "1.5.0");
                nowhere.Arm();
                nowhere.Violation();
                nowhere.Clear();
                Check(nowhere.Blocked() == null, "crash guard: a file it can't write blocks nothing and doesn't throw");
            }
            finally { Directory.Delete(dir, true); }
        }

        private static void ScreenSourcesTests()
        {
            var ppi = new FakeSource(CaptureSources.Ppi, 300, Solid(100));
            var plane = new FakeSource(CaptureSources.VideoPlane, 300, Solid(200));
            var screen = new FakeSource(CaptureSources.Screen, 300, Solid(50));
            var auto = CaptureSources.ForMode(CaptureBackend.Auto, ppi, plane, screen);
            Check(auto.Count == 3 && auto[2].Item1 == screen && auto[2].Item2 == CaptureSources.WhenBetterGone,
                "auto: the screen capture last, only when the better captures are gone");
            Check(CaptureSources.ForMode(CaptureBackend.Parallel, ppi, plane, screen).TrueForAll(s => s.Item1 != screen),
                "parallel: no screen capture (untested ABI, never next to the captures that work)");
            var only = CaptureSources.ForMode(CaptureBackend.Screen, ppi, plane, screen);
            Check(only.Count == 1 && only[0].Item1 == screen && only[0].Item2 == 0, "screen: the screen capture only");
            var warnings = new List<string>();
            Check(CaptureSources.ParseMode(@"{ ""captureBackend"": ""screen"" }", warnings) == CaptureBackend.Screen && warnings.Count == 0, "captureBackend screen");

            // Neither the hardware capture nor the video plane (an AU9000 with a Public
            // certificate): the screen capture joins and its frames go out.
            var sink = new Sink();
            var noPpi = new FakeSource(CaptureSources.Ppi, 300, Solid(100), CaptureFailure.Symbols);
            var noPlane = new FakeSource(CaptureSources.VideoPlane, 300, Solid(200), CaptureFailure.Library);
            screen = new FakeSource(CaptureSources.Screen, 300, Solid(50));
            using (var sources = Sources(sink, (noPpi, 0), (noPlane, CaptureSources.VideoPlaneJoinAfterMs), (screen, CaptureSources.WhenBetterGone)))
            {
                sources.Start();
                Check(WaitFor(() => sources.Chosen == CaptureSources.Screen && sink.Last?.Rgb[0] == 50),
                    "no hardware capture, no video plane: the screen capture joins and its frames go out");
                Check(CaptureJson(sources).GetProperty("backend").GetString() == "screen", "status: backend screen");
            }

            // The video plane runs but has no picture (a menu): the screen capture stays off.
            sink = new Sink();
            noPpi = new FakeSource(CaptureSources.Ppi, 300, Solid(100), CaptureFailure.Symbols);
            plane = new FakeSource(CaptureSources.VideoPlane, 300, Solid(200)) { Producing = false, NoPictureFrames = true };
            screen = new FakeSource(CaptureSources.Screen, 300, Solid(50));
            using (var sources = Sources(sink, (noPpi, 0), (plane, 0), (screen, CaptureSources.WhenBetterGone)))
            {
                sources.Start();
                Check(WaitFor(() => Volatile.Read(ref plane.Runs) == 1), "video plane started");
                Thread.Sleep(800);
                Check(Volatile.Read(ref screen.Runs) == 0 && !sources.IsActive(CaptureSources.Screen),
                    "a video plane without a picture is not gone: the screen capture never starts");
            }

            // The hardware capture works: the screen capture never starts.
            sink = new Sink();
            ppi = new FakeSource(CaptureSources.Ppi, 300, Solid(100));
            screen = new FakeSource(CaptureSources.Screen, 300, Solid(50));
            using (var sources = Sources(sink, (ppi, 0), (new FakeSource(CaptureSources.VideoPlane, 300, Solid(200)), 300), (screen, CaptureSources.WhenBetterGone)))
            {
                sources.Start();
                Check(WaitFor(() => sources.Chosen == CaptureSources.Ppi), "hardware capture works");
                Thread.Sleep(600);
                Check(Volatile.Read(ref screen.Runs) == 0, "where the hardware capture works the screen capture never starts");
            }

            // None of the three: the status reports the video plane's error (it says what would help).
            noPpi = new FakeSource(CaptureSources.Ppi, 300, Solid(100), CaptureFailure.Symbols);
            noPlane = new FakeSource(CaptureSources.VideoPlane, 300, Solid(200), CaptureFailure.Library);
            var noScreen = new FakeSource(CaptureSources.Screen, 300, Solid(50), CaptureFailure.Library);
            using (var sources = Sources(new Sink(), (noPpi, 0), (noPlane, CaptureSources.VideoPlaneJoinAfterMs), (noScreen, CaptureSources.WhenBetterGone)))
            {
                sources.Start();
                Check(WaitFor(() =>
                    {
                        if (Volatile.Read(ref noScreen.Runs) != 1) return false;
                        var j = CaptureJson(sources);
                        return j.GetProperty("backend").GetString() == "videoPlane" && j.GetProperty("failure").GetString() == "library"
                               && Source(j, "screen").GetProperty("state").GetString() == "unavailable";
                    }),
                    "none of the three: the primary is the video plane's failure, the screen capture's is in sources");
            }
        }
    }
}
