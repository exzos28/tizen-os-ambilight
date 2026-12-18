// Tests for HyperHDR's full frame (#74): the NV12 downsampler, HyperHdrFeed's choices, the video
// plane pinned while HyperHDR wants pictures, the hyperhdr.fullFrame setting, and pictures from
// the software-capture loop.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace Service
{
    static partial class Program
    {
        private static void FullFrameTests()
        {
            DownsamplerTests();
            FeedTests();
            PinTests();
            FullFrameConfigTests();
            LoopPictureTests();
        }

        private static byte[] Rgb(double y, double u, double v, bool full = false)
        {
            var o = new byte[3];
            if (full) Nv12EdgeSampler.ToRgbFull(y, u, v, o); else Nv12EdgeSampler.ToRgb(y, u, v, o);
            return o;
        }

        // Every channel within 1.
        private static bool Near(byte[] a, byte[] b) =>
            Math.Abs(a[0] - b[0]) <= 1 && Math.Abs(a[1] - b[1]) <= 1 && Math.Abs(a[2] - b[2]) <= 1;

        private static byte[] PixelAt(PictureFrame p, int x, int y) =>
            new[] { p.Rgb[(y * p.Width + x) * 3], p.Rgb[(y * p.Width + x) * 3 + 1], p.Rgb[(y * p.Width + x) * 3 + 2] };

        // An NV12 frame in four quadrants (YUV per quadrant: top-left, top-right, bottom-left, bottom-right).
        private static (byte[] y, byte[] uv) Quadrants(int w, int h, int pitch, int[][] yuv)
        {
            var y = new byte[pitch * h];
            var uv = new byte[pitch * (h / 2)];
            for (int row = 0; row < h; row++)
                for (int col = 0; col < w; col++)
                    y[row * pitch + col] = (byte)yuv[(row < h / 2 ? 0 : 2) + (col < w / 2 ? 0 : 1)][0];
            for (int row = 0; row < h / 2; row++)
                for (int col = 0; col < w; col += 2)
                {
                    var q = yuv[(row < h / 4 ? 0 : 2) + (col < w / 2 ? 0 : 1)];
                    uv[row * pitch + col] = (byte)q[1];
                    uv[row * pitch + col + 1] = (byte)q[2];
                }
            return (y, uv);
        }

        private static void DownsamplerTests()
        {
            // Video range: red, green / blue, white (BT.601).
            int[][] q = { new[] { 81, 90, 240 }, new[] { 145, 54, 34 }, new[] { 41, 240, 110 }, new[] { 235, 128, 128 } };
            var (y, uv) = Quadrants(960, 540, 960, q);
            var p = Nv12Downsampler.Downsample(y, uv, new PlaneGeometry(960, 540, 960, 960), false);
            Check(p != null && p.Width == 160 && p.Height == 90 && p.Rgb.Length == 160 * 90 * 3, "960×540 → a 160×90 picture");
            Check(Near(PixelAt(p, 0, 0), Rgb(81, 90, 240)) && Near(PixelAt(p, 159, 0), Rgb(145, 54, 34))
                  && Near(PixelAt(p, 0, 89), Rgb(41, 240, 110)) && Near(PixelAt(p, 159, 89), Rgb(235, 128, 128)),
                "picture corners: top-left, top-right, bottom-left, bottom-right in place, converted like the edge samples (within 1)");
            Check(Near(PixelAt(p, 79, 44), Rgb(81, 90, 240)) && Near(PixelAt(p, 80, 45), Rgb(235, 128, 128)),
                "quadrant borders fall between output pixels (6×6 blocks)");

            var (yp, uvp) = Quadrants(960, 540, 1024, q);
            var pp = Nv12Downsampler.Downsample(yp, uvp, new PlaneGeometry(960, 540, 1024, 1024), false);
            Check(pp != null && pp.Rgb.AsSpan().SequenceEqual(p.Rgb), "a pitch wider than the frame gives the same picture");

            var (ys, uvs) = Quadrants(320, 180, 320, new[] { new[] { 128, 128, 128 }, new[] { 128, 128, 128 }, new[] { 128, 128, 128 }, new[] { 128, 128, 128 } });
            var ps = Nv12Downsampler.Downsample(ys, uvs, new PlaneGeometry(320, 180, 320, 320), true);
            Check(ps != null && Dist(PixelAt(ps, 80, 45), new byte[] { 128, 128, 128 }) == 0 && ps.MeanRgb == 128, "320×180 full range (the screen capture): grey stays grey");

            // The fixed-point colour stays within 1 of the double conversion the edge samples use.
            int worst = 0;
            var fixedRgb = new byte[3];
            var exact = new byte[3];
            foreach (bool full in new[] { false, true })
                for (int sum = 0; sum <= 4 * 255; sum++)
                    for (int u = 0; u <= 255; u += 5)
                        for (int v = 0; v <= 255; v += 5)
                        {
                            Nv12Downsampler.Rgb(full ? Nv12Downsampler.Full : Nv12Downsampler.Video, sum, u, v, fixedRgb, 0);
                            if (full) Nv12EdgeSampler.ToRgbFull(sum / 4.0, u, v, exact); else Nv12EdgeSampler.ToRgb(sum / 4.0, u, v, exact);
                            for (int c = 0; c < 3; c++) worst = Math.Max(worst, Math.Abs(fixedRgb[c] - exact[c]));
                        }
            Check(worst <= 1, $"fixed-point colour within 1 of ToRgb / ToRgbFull for every luma sum, U and V in steps of 5 (worst {worst})");

            Check(Nv12Downsampler.Downsample(ys, uvs, new PlaneGeometry(100, 50, 100, 100), false) == null, "a frame smaller than the picture: none");
            Check(Nv12Downsampler.Downsample(new byte[100], uv, new PlaneGeometry(960, 540, 960, 960), false) == null, "buffers too small for the frame: none");
            Check(HyperHdrImage.Of(p).Width == 160 && HyperHdrImage.Of(p).Picture == p && HyperHdrImage.Of(Solid(1)).Width == 0, "HyperHdrImage: a picture at its size, edges at the configured one");
        }

        private static PictureFrame Pic(byte value)
        {
            var rgb = new byte[160 * 90 * 3];
            Array.Fill(rgb, value);
            return new PictureFrame(160, 90, rgb);
        }

        private static JsonElement FeedJson(HyperHdrFeed feed, long now) =>
            JsonDocument.Parse(StatusJson.Build(w => { w.WriteStartObject(); feed.WriteJson(w, now); w.WriteEndObject(); })).RootElement;

        private static void FeedTests()
        {
            var sent = new List<HyperHdrImage>();
            bool connected = true, paused = false;
            var feed = new HyperHdrFeed(sent.Add, () => connected, () => paused, (e, d) => { });
            const string Vp = CaptureSources.VideoPlane, Hw = CaptureSources.Ppi;

            feed.OnEdges(Solid(100), Hw, 0);
            Check(sent.Count == 1 && sent[0].Edges != null && sent[0].Width == 0 && !feed.Wanted, "full frame off: the edges at the configured size, no pictures wanted");
            Check(FeedJson(feed, 0).GetProperty("image").GetString() == "edges" && !FeedJson(feed, 0).GetProperty("fullFrame").GetBoolean(), "status: full frame off, edges");

            feed.FullFrame = true;
            Check(feed.Wanted, "full frame on and HyperHDR connected: pictures wanted");
            connected = false;
            Check(!feed.Wanted && FeedJson(feed, 0).GetProperty("edgesWhy").GetString() == "disconnected", "HyperHDR not connected: no pictures wanted");
            connected = true;

            sent.Clear();
            feed.OnEdges(Solid(100), Hw, 0);
            Check(sent.Count == 1 && sent[0].Width == 160 && sent[0].Height == 90, "full frame on, no picture: the edges at 160×90 (HyperHDR's size doesn't change)");

            sent.Clear();
            for (long t = 0; t <= 400; t += 100) feed.OnPicture(Pic(100), Vp, 1000, t);
            feed.OnEdges(Solid(100), Hw, 450);
            Check(sent.Count == 1 && sent[0].Edges != null, "pictures for less than SwitchUpMs: still the edges");
            Check(FeedJson(feed, 450).GetProperty("edgesWhy").GetString() == "starting", "status: starting");
            feed.OnPicture(Pic(100), Vp, 1000, 500);
            Check(sent.Count == 2 && sent[1].Picture != null, "after 500 ms of pictures: the pictures");
            feed.OnEdges(Solid(100), Hw, 550);
            Check(sent.Count == 2, "while the pictures are fresh, the edges don't reach HyperHDR");
            var j = FeedJson(feed, 550);
            Check(j.GetProperty("image").GetString() == "picture" && j.GetProperty("pictures").GetInt64() == 1 && !j.TryGetProperty("edgesWhy", out _), "status: picture, 1 sent");

            feed.OnEdges(Solid(100), Hw, 1400);
            Check(sent.Count == 2, "a gap shorter than the stale time keeps the picture");
            feed.OnEdges(Solid(100), Hw, 1600);
            Check(sent.Count == 3 && sent[2].Edges != null && sent[2].Width == 160, "pictures stopped (stale): the edges at once");
            Check(FeedJson(feed, 1600).GetProperty("edgesWhy").GetString() == "noPicture", "status: no picture");

            paused = true;
            feed.OnPicture(Pic(100), Vp, 1000, 1700);
            Check(sent.Count == 3, "paused: pictures are dropped");
            paused = false;

            // Dark check: the plane goes black while the hardware capture still sees a picture.
            sent.Clear();
            feed = new HyperHdrFeed(sent.Add, () => true, () => false, (e, d) => { }) { FullFrame = true };
            for (long t = 0; t <= 600; t += 100) feed.OnPicture(Pic(100), Vp, 1000, t);
            int pictures = sent.Count;
            Check(pictures > 0 && sent[sent.Count - 1].Picture != null, "bright pictures are used");
            for (long t = 700; t < 1700; t += 100) { feed.OnPicture(Pic(0), Vp, 1000, t); feed.OnEdges(Solid(100), Hw, t + 50); }
            Check(sent.TrueForAll(i => i.Picture != null), "dark for less than DarkMs: still the pictures");
            feed.OnPicture(Pic(0), Vp, 1000, 1700);
            feed.OnEdges(Solid(100), Hw, 1750);
            Check(sent[sent.Count - 1].Edges != null, "dark for DarkMs while the hardware capture is bright: the edges");
            Check(FeedJson(feed, 1750).GetProperty("edgesWhy").GetString() == "dark", "status: dark");
            feed.OnPicture(Pic(100), Vp, 1000, 1800);
            Check(sent[sent.Count - 1].Edges != null, "after the dark fallback one bright picture doesn't switch back at once");
            feed.OnPicture(Pic(100), Vp, 1000, 2300);
            Check(sent[sent.Count - 1].Picture != null, "bright again: back to the pictures");

            // A fade to black seen by both captures doesn't switch.
            sent.Clear();
            feed = new HyperHdrFeed(sent.Add, () => true, () => false, (e, d) => { }) { FullFrame = true };
            for (long t = 0; t <= 600; t += 100) feed.OnPicture(Pic(100), Vp, 1000, t);
            for (long t = 700; t <= 3000; t += 100) { feed.OnPicture(Pic(0), Vp, 1000, t); feed.OnEdges(Solid(0), Hw, t + 50); }
            Check(sent.TrueForAll(i => i.Picture != null), "black on both captures (a fade): the pictures stay");

            feed.FullFrame = false;
            sent.Clear();
            feed.OnEdges(Solid(100), Hw, 3100);
            Check(sent.Count == 1 && sent[0].Width == 0, "full frame switched off: the edges at the configured size again");
        }

        private static void PinTests()
        {
            var sink = new Sink();
            var ppi = new FakeSource(CaptureSources.Ppi, 300, Solid(100));
            var plane = new FakeSource(CaptureSources.VideoPlane, 300, Solid(200));
            var want = new[] { false };
            using var sources = Sources(sink, 400, (ppi, 0), (plane, 60_000));
            Check(sources.Pin(CaptureSources.VideoPlane, () => Volatile.Read(ref want[0])) && !sources.Pin("nothing", () => true),
                "Pin finds the video plane, not a source the mode doesn't have");
            sources.Start();
            Check(WaitFor(() => sources.Chosen == CaptureSources.Ppi), "hardware capture works");
            Thread.Sleep(300);
            Check(Volatile.Read(ref plane.Runs) == 0, "not pinned: the video plane waits");

            Volatile.Write(ref want[0], true);
            Check(WaitFor(() => Volatile.Read(ref plane.Runs) == 1 && sources.IsActive(CaptureSources.VideoPlane)),
                "pinned: the video plane starts though the hardware capture works");
            Thread.Sleep(900);
            Check(sources.IsActive(CaptureSources.VideoPlane) && sources.Chosen == CaptureSources.Ppi,
                "pinned: it doesn't step back after leaveAfterMs, and the ESP32 still gets the hardware capture");

            Volatile.Write(ref want[0], false);
            Check(WaitFor(() => !sources.IsActive(CaptureSources.VideoPlane)), "unpinned: it steps back after leaveAfterMs");
            Volatile.Write(ref want[0], true);
            Check(WaitFor(() => sources.IsActive(CaptureSources.VideoPlane)), "pinned again: it comes back from standby");
        }

        private static void FullFrameConfigTests()
        {
            string tmp = Path.Combine(Path.GetTempPath(), "fullframe-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                string package = RepoPath("tv/service/res/ambilight.json");
                string saved = Path.Combine(tmp, "outputs.json");

                // A file saved by 1.5.x has no fullFrame: still valid, the HyperHDR target kept.
                File.WriteAllText(saved, @"{""esp32"":{""enabled"":true},""hyperhdr"":{""enabled"":true,""host"":""192.168.1.5"",""port"":19400,""priority"":150}}");
                var cfg = OutputConfig.LoadEffective(package, saved);
                Check(cfg.Source == OutputSource.Saved && cfg.HyperHdr.Host == "192.168.1.5" && !cfg.HyperHdr.FullFrame,
                    "a 1.5.x saved file without fullFrame still loads (the HyperHDR host isn't lost)");

                Check(OutputConfig.ParseCommand(@"{""esp32"":{""enabled"":true},""hyperhdr"":{""enabled"":true,""host"":""h"",""port"":19400,""fullFrame"":true}}", null, out var on) == null && on.HyperHdr.FullFrame,
                    "set-outputs with fullFrame true");
                Check(OutputConfig.ParseCommand(@"{""esp32"":{""enabled"":true},""hyperhdr"":{""enabled"":true,""host"":""h"",""port"":19400}}", null, out var off) == null && !off.HyperHdr.FullFrame,
                    "set-outputs without fullFrame (an older launcher): off");
                string err = OutputConfig.ParseCommand(@"{""esp32"":{""enabled"":true},""hyperhdr"":{""enabled"":true,""host"":""h"",""port"":19400,""fullFrame"":""yes""}}", null, out _);
                Check(err != null && err.Contains("hyperhdr.fullFrame must be true or false"), "fullFrame must be a boolean");
                Check(on.HyperHdr.SameAs(off.HyperHdr), "SameAs ignores fullFrame: switching it doesn't reconnect HyperHDR");

                on.Save(saved);
                Check(OutputConfig.LoadEffective(package, saved).HyperHdr.FullFrame, "fullFrame is saved and loaded");
                Check(StatusJson.Build(on.WriteJson).Contains("\"fullFrame\":true"), "the status's outputs show fullFrame");

                Check(OutputConfig.Parse(@"{ ""hyperhdr"": { ""enabled"": true, ""host"": ""h"", ""fullFrame"": true } }").HyperHdr.FullFrame,
                    "res/ambilight.json: hyperhdr.fullFrame");
                var bad = OutputConfig.Parse(@"{ ""hyperhdr"": { ""enabled"": true, ""host"": ""h"", ""fullFrame"": 1 } }");
                Check(!bad.HyperHdr.FullFrame && bad.HyperHdr.Enabled && bad.Warnings.Exists(w => w.Contains("fullFrame")),
                    "res/ambilight.json: a bad fullFrame is a warning, HyperHDR stays on");
            }
            finally { Directory.Delete(tmp, true); }
        }

        private sealed class PictureSink : IPictureSink
        {
            public bool Wanted { get; set; }
            public readonly List<PictureFrame> Pictures = new List<PictureFrame>();
            public void Offer(PictureFrame picture) => Pictures.Add(picture);
        }

        private static void LoopPictureTests()
        {
            var pictures = new PictureSink { Wanted = true };
            var cts = new CancellationTokenSource();
            var plane = new FakePlane(new[] { 0, -1, 0 }, (960, 540), cts, 3);
            VideoPlaneCapture.Run(plane, 4, 3, f => { }, (e, d) => { }, new CaptureStatus(), cts.Token, Fast, pictures);
            Check(pictures.Pictures.Count == 2 && pictures.Pictures[0].Width == 160 && pictures.Pictures[0].Height == 90,
                "the loop makes a picture from each frame (not from \"no picture\")");

            pictures = new PictureSink { Wanted = false };
            cts = new CancellationTokenSource();
            plane = new FakePlane(new[] { 0, 0, 0 }, (960, 540), cts, 3);
            VideoPlaneCapture.Run(plane, 4, 3, f => { }, (e, d) => { }, new CaptureStatus(), cts.Token, Fast, pictures);
            Check(pictures.Pictures.Count == 0, "nobody wants pictures: none are made");
        }
    }
}
