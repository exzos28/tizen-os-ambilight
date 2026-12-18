// Tests for the Tizen-independent parts of tv/service. No test framework on purpose:
// it runs as a plain console app in CI.
//
//   dotnet run                          unit tests; writes FlatBuffers samples to ./out and the
//                                       service's status / command JSON to ./out/contract
//   dotnet run -- -e2e HOST PORT HTTP   live session against a running HyperHDR
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using Google.FlatBuffers;

namespace Service
{
    static partial class Program
    {
        private static int _failures;

        static int Main(string[] args)
        {
            if (args.Length >= 1 && args[0] == "-e2e")
                return EndToEnd(args[1], int.Parse(args[2]), int.Parse(args[3]));

            LazyLoadTests();   // first: before anything else touches Google.FlatBuffers
            EdgeImageTests();
            ProtocolTests();
            ConfigTests();
            CommandConfigTests();
            SavedConfigTests();
            StatusTests();
            ServiceStatusTests();
            CommandTests();
            CaptureSettingsTests();
            CaptureLoopTests();
            VideoPlaneTests();
            ParallelCaptureTests();
            FullFrameTests();
            WriteSamples("out");
            WriteContractSamples(Path.Combine("out", "contract"));

            Console.WriteLine(_failures == 0 ? "ALL TESTS PASSED" : $"{_failures} FAILURE(S)");
            return _failures == 0 ? 0 : 1;
        }

        private static void Check(bool ok, string what)
        {
            Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
            if (!ok) _failures++;
        }

        // ---------------------------------------------------------------- Lazy loading

        private static bool IsLoaded(string assemblyName)
        {
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                if (a.GetName().Name == assemblyName) return true;
            return false;
        }

        // The service must not load Google.FlatBuffers unless HyperHDR is enabled: config
        // parsing (which validates the HyperHDR section), the status JSON with HyperHDR off and
        // the edge image must all work without it.
        private static void LazyLoadTests()
        {
            var cfg = OutputConfig.Parse(@"{ ""hyperhdr"": { ""enabled"": true, ""host"": ""10.0.0.5"", ""priority"": 100 } }");
            OutputConfig.ParseCommand(@"{ ""esp32"": { ""enabled"": true }, ""hyperhdr"": { ""enabled"": true, ""host"": ""h"", ""port"": 1, ""priority"": 50 } }", null, out _);
            var status = new CaptureStatus();
            status.Frame(DistinctFrame(), 140, 14, 0, 0);
            StatusJson.Build(w => StatusJson.WriteService(w, "1.0.0", status, null, null, cfg));
            EdgeImage.Render(DistinctFrame(), 16, 9);
            Check(!IsLoaded("Google.FlatBuffers"), "config, set-outputs parsing, status JSON and edge image don't load Google.FlatBuffers");
        }

        // ---------------------------------------------------------------- EdgeImage

        // h=4, v=3; every sample gets a unique color so orientation mistakes show up.
        private static EdgeFrame DistinctFrame()
        {
            int h = 4, v = 3, n = 2 * (h + v);
            var rgb = new byte[n * 3];
            for (int i = 0; i < n; i++) { rgb[i * 3] = (byte)(i * 18); rgb[i * 3 + 1] = (byte)(255 - i * 18); rgb[i * 3 + 2] = (byte)(i * 7); }
            return new EdgeFrame(h, v, rgb);
        }

        private static byte[] Px(byte[] img, int w, int x, int y) => new[] { img[(y * w + x) * 3], img[(y * w + x) * 3 + 1], img[(y * w + x) * 3 + 2] };
        private static byte[] Sample(EdgeFrame f, int offset, int i) => new[] { f.Rgb[offset + i * 3], f.Rgb[offset + i * 3 + 1], f.Rgb[offset + i * 3 + 2] };
        private static bool Same(byte[] a, byte[] b) => a[0] == b[0] && a[1] == b[1] && a[2] == b[2];
        private static int Dist(byte[] a, byte[] b) => Math.Abs(a[0] - b[0]) + Math.Abs(a[1] - b[1]) + Math.Abs(a[2] - b[2]);

        // The sample (by flat index) whose color is closest to the pixel.
        private static int Closest(EdgeFrame f, byte[] px)
        {
            int best = -1, bestD = int.MaxValue, n = 2 * (f.H + f.V);
            for (int i = 0; i < n; i++)
            {
                int d = Dist(px, new[] { f.Rgb[i * 3], f.Rgb[i * 3 + 1], f.Rgb[i * 3 + 2] });
                if (d < bestD) { bestD = d; best = i; }
            }
            return best;
        }

        private static void EdgeImageTests()
        {
            var f = DistinctFrame();
            int w = 64, h = 36;
            var img = EdgeImage.Render(f, w, h);
            Check(img.Length == w * h * 3, "image size is w*h*3");

            // Corners: the first/last sample of an edge sits exactly on its corner.
            Check(Same(Px(img, w, 0, 0), Sample(f, f.TopOffset, 0)), "top-left pixel = first top sample");
            Check(Same(Px(img, w, w - 1, 0), Sample(f, f.TopOffset, f.H - 1)), "top-right pixel = last top sample");
            Check(Same(Px(img, w, 0, h - 1), Sample(f, f.BottomOffset, f.H - 1)), "bottom-left pixel = last bottom sample (bottom runs right → left)");

            // Orientation along each edge (flat sample indices: top 0-3, right 4-6, bottom 7-10, left 11-13).
            Check(Closest(f, Px(img, w, w - 1, 1)) == 4, "right edge near the top ≈ first right sample");
            Check(Closest(f, Px(img, w, w - 1, h - 2)) == 6, "right edge near the bottom ≈ last right sample");
            Check(Closest(f, Px(img, w, 1, h - 1)) == 10, "bottom edge near the left ≈ last bottom sample");
            Check(Closest(f, Px(img, w, w - 2, h - 1)) == 7, "bottom edge near the right ≈ first bottom sample");
            Check(Closest(f, Px(img, w, 0, h - 2)) == 11, "left edge near the bottom ≈ first left sample");
            Check(Closest(f, Px(img, w, 0, 1)) == 13, "left edge near the top ≈ last left sample");

            // Linear interpolation: halfway between the 2nd and 3rd top samples.
            var mid = Px(img, w, (w - 1) / 2, 0);
            var a = Sample(f, f.TopOffset, 1); var b = Sample(f, f.TopOffset, 2);
            bool between = true;
            for (int c = 0; c < 3; c++) between &= mid[c] >= Math.Min(a[c], b[c]) && mid[c] <= Math.Max(a[c], b[c]);
            Check(between, "top-centre pixel is interpolated between the two middle top samples");

            // Rendering into a reused buffer gives the same image, whatever was in it before.
            var reused = new byte[w * h * 3];
            for (int i = 0; i < reused.Length; i++) reused[i] = 0xAB;
            Check(ReferenceEquals(EdgeImage.Render(f, w, h, reused), reused) && reused.AsSpan().SequenceEqual(img),
                "rendering into a reused buffer overwrites it with the same image");

            // Uniform frame → uniform image.
            var red = new byte[2 * (4 + 3) * 3];
            for (int i = 0; i < red.Length; i += 3) red[i] = 200;
            var u = EdgeImage.Render(new EdgeFrame(4, 3, red), 32, 18);
            bool uniform = true;
            for (int i = 0; i < u.Length; i += 3) uniform &= u[i] == 200 && u[i + 1] == 0 && u[i + 2] == 0;
            Check(uniform, "uniform frame renders a uniform image");

            // Single sample per edge.
            var one = new EdgeFrame(1, 1, new byte[] { 10, 0, 0, 0, 20, 0, 0, 0, 30, 40, 0, 0 });
            var o = EdgeImage.Render(one, 16, 16);
            Check(Same(Px(o, 16, 8, 0), new byte[] { 10, 0, 0 }) && Same(Px(o, 16, 15, 8), new byte[] { 0, 20, 0 })
                  && Same(Px(o, 16, 8, 15), new byte[] { 0, 0, 30 }) && Same(Px(o, 16, 0, 8), new byte[] { 40, 0, 0 }),
                  "one sample per edge fills each edge with that sample");

            // The same bytes as interpolating every pixel on its own (the first version), at any size.
            var random = new Random(7);
            var frames = new List<EdgeFrame> { f, one, new EdgeFrame(4, 3, red) };
            foreach (var (fh, fv) in new[] { (4, 3), (8, 5), (2, 1) })
            {
                var bytes = new byte[2 * (fh + fv) * 3];
                random.NextBytes(bytes);
                frames.Add(new EdgeFrame(fh, fv, bytes));
            }
            bool same = true;
            foreach (var frame in frames)
                foreach (var (rw, rh) in new[] { (64, 36), (160, 90), (8, 8), (9, 17), (33, 8), (256, 144) })
                    same &= EdgeImage.Render(frame, rw, rh).AsSpan().SequenceEqual(ReferenceEdgeImage(frame, rw, rh));
            Check(same, "the edge image is the same as rendering every pixel on its own, for 6 frames at 6 sizes");
        }

        // EdgeImage.Render as it was before it interpolated each edge once: every pixel on its own.
        private static byte[] ReferenceEdgeImage(EdgeFrame frame, int width, int height)
        {
            var img = new byte[width * height * 3];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    double dTop = y + 0.5, dBottom = height - y - 0.5, dLeft = x + 0.5, dRight = width - x - 0.5;
                    double min = Math.Min(Math.Min(dTop, dBottom), Math.Min(dLeft, dRight));
                    int baseOffset, count;
                    double s;
                    if (min == dTop) { baseOffset = frame.TopOffset; count = frame.H; s = (double)x / (width - 1); }
                    else if (min == dRight) { baseOffset = frame.RightOffset; count = frame.V; s = (double)y / (height - 1); }
                    else if (min == dBottom) { baseOffset = frame.BottomOffset; count = frame.H; s = (double)(width - 1 - x) / (width - 1); }
                    else { baseOffset = frame.LeftOffset; count = frame.V; s = (double)(height - 1 - y) / (height - 1); }
                    int o = (y * width + x) * 3;
                    if (count == 1) { for (int c = 0; c < 3; c++) img[o + c] = frame.Rgb[baseOffset + c]; continue; }
                    double t = s * (count - 1);
                    int lo = Math.Min((int)t, count - 1), hi = Math.Min(lo + 1, count - 1);
                    double fr = t - lo;
                    for (int c = 0; c < 3; c++)
                        img[o + c] = (byte)Math.Round(frame.Rgb[baseOffset + lo * 3 + c] + (frame.Rgb[baseOffset + hi * 3 + c] - frame.Rgb[baseOffset + lo * 3 + c]) * fr);
                }
            return img;
        }

        // ---------------------------------------------------------------- Protocol

        // Reads a Request with a hand-written table walk (separate from flatc, which CI also runs).
        private static (byte type, Table cmd) ReadRequest(byte[] buf)
        {
            var bb = new ByteBuffer(buf);
            var req = new Table(bb.GetInt(0), bb);
            int o = req.__offset(4);
            byte type = o != 0 ? bb.Get(req.bb_pos + o) : (byte)0;
            o = req.__offset(6);
            return (type, new Table(req.__indirect(req.bb_pos + o), bb));
        }

        private static void ProtocolTests()
        {
            var reg = HyperHdrProtocol.EncodeRegister("Tizen Ambilight", 150);
            var (type, cmd) = ReadRequest(reg);
            Check(type == 4, "Register request has command_type 4");
            int o = cmd.__offset(4);
            Check(o != 0 && cmd.__string(cmd.bb_pos + o) == "Tizen Ambilight", "Register origin round-trips");
            o = cmd.__offset(6);
            Check(o != 0 && cmd.bb.GetInt(cmd.bb_pos + o) == 150, "Register priority round-trips");

            var rgb = new byte[8 * 8 * 3];
            for (int i = 0; i < rgb.Length; i++) rgb[i] = (byte)i;
            var img = HyperHdrProtocol.EncodeRawImage(rgb, 8, 8);
            (type, cmd) = ReadRequest(img);
            Check(type == 2, "Image request has command_type 2");
            o = cmd.__offset(4);
            Check(o != 0 && cmd.bb.Get(cmd.bb_pos + o) == 1, "Image data_type is RawImage (1)");
            Check(cmd.__offset(8) == 0, "Image duration left at default (-1)");
            var raw = new Table(cmd.__indirect(cmd.bb_pos + cmd.__offset(6)), cmd.bb);
            Check(raw.bb.GetInt(raw.bb_pos + raw.__offset(6)) == 8 && raw.bb.GetInt(raw.bb_pos + raw.__offset(8)) == 8, "RawImage width/height round-trip");
            var data = raw.__vector_as_array<byte>(4);
            Check(data != null && data.Length == rgb.Length && data[5] == 5 && data[rgb.Length - 1] == (byte)(rgb.Length - 1), "RawImage data round-trips");

            var framed = HyperHdrProtocol.Frame(new byte[0x010203]);
            Check(framed[0] == 0 && framed[1] == 1 && framed[2] == 2 && framed[3] == 3 && framed.Length == 4 + 0x010203, "length prefix is 4-byte big-endian");
            Check(HyperHdrProtocol.ReadLength(new byte[] { 0, 0, 1, 0 }) == 256, "ReadLength parses big-endian");

            // Reply decoding, built the way HyperHDR's reply.fbs lays it out.
            var b = new FlatBufferBuilder(64);
            var err = b.CreateString("bad image");
            b.StartTable(3); b.AddOffset(0, err.Value, 0); b.AddInt(2, 150, -1); b.Finish(b.EndTable());
            var r = HyperHdrProtocol.DecodeReply(b.SizedByteArray());
            Check(r.Error == "bad image" && r.Registered == 150 && r.Video == -1, "Reply decodes error/registered and defaults video to -1");
        }

        // ---------------------------------------------------------------- Config

        private static void ConfigTests()
        {
            var d = OutputConfig.Parse("{}");
            Check(d.Esp32Enabled && !d.HyperHdr.Enabled && d.Warnings.Count == 0, "empty config = ESP32 only, no warnings");

            var shipped = OutputConfig.Load(Path.Combine(AppContext.BaseDirectory, "../../../../../../tv/service/res/ambilight.json"));
            Check(shipped.Esp32Enabled && !shipped.HyperHdr.Enabled && shipped.Warnings.Count == 0, "shipped res/ambilight.json parses cleanly (comments allowed)");

            var ok = OutputConfig.Parse(@"{ ""hyperhdr"": { ""enabled"": true, ""host"": "" 192.168.1.50 "", ""priority"": 100 } }");
            Check(ok.HyperHdr.Enabled && ok.HyperHdr.Host == "192.168.1.50" && ok.HyperHdr.Priority == 100 && ok.HyperHdr.Port == 19400, "valid HyperHDR section is enabled, host trimmed, defaults kept");

            var noHost = OutputConfig.Parse(@"{ ""hyperhdr"": { ""enabled"": true } }");
            Check(!noHost.HyperHdr.Enabled && noHost.Warnings.Count > 0, "enabled without host → disabled with a warning");

            var badPrio = OutputConfig.Parse(@"{ ""hyperhdr"": { ""enabled"": true, ""host"": ""h"", ""priority"": 300 } }");
            Check(!badPrio.HyperHdr.Enabled && badPrio.Warnings.Exists(w => w.Contains("priority")), "priority outside 50..250 → disabled with a warning");

            var badJson = OutputConfig.Parse("{ not json");
            Check(badJson.Esp32Enabled && !badJson.HyperHdr.Enabled && badJson.Warnings.Count == 1, "invalid JSON → defaults with a warning");

            var off = OutputConfig.Parse(@"{ ""esp32"": { ""enabled"": false } }");
            Check(!off.Esp32Enabled, "esp32.enabled=false is honoured");

            var notObject = OutputConfig.Parse(@"{ ""esp32"": false }");
            Check(notObject.Esp32Enabled && notObject.Warnings.Exists(w => w.Contains("esp32 must be an object")), "\"esp32\": false (not an object) → warning, ESP32 left on");

            var missing = OutputConfig.Load("/nonexistent/ambilight.json");
            Check(missing.Esp32Enabled && missing.Warnings.Count == 1, "missing file → defaults with a warning");
        }

        // ---------------------------------------------------------------- set-outputs payload

        // A file of the repository (the tests run from Tests/bin/<config>/net8.0).
        private static string RepoPath(string relative) =>
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../..", relative));

        private const string OutputsBoth = @"{ ""esp32"": { ""enabled"": true }, ""hyperhdr"": { ""enabled"": true, ""host"": "" 192.168.1.50 "", ""port"": 19400, ""priority"": 100 } }";

        private static void CommandConfigTests()
        {
            string error = OutputConfig.ParseCommand(OutputsBoth, null, out var cfg);
            Check(error == null && cfg.Esp32Enabled && cfg.HyperHdr.Enabled && cfg.HyperHdr.Host == "192.168.1.50"
                  && cfg.HyperHdr.Priority == 100 && cfg.Source == OutputSource.Saved && cfg.Warnings.Count == 0,
                "set-outputs: valid outputs are taken, host trimmed, source saved");

            error = OutputConfig.ParseCommand(@"{ ""esp32"": { ""enabled"": false }, ""hyperhdr"": { ""enabled"": false, ""host"": """", ""port"": 19400 } }", null, out cfg);
            Check(error == null && !cfg.Esp32Enabled && !cfg.HyperHdr.Enabled && cfg.HyperHdr.Priority == 150,
                "set-outputs: both off, empty host allowed while disabled, priority defaults to 150");

            // A TV keyboard typed "192\u060C168.50.184" (the Arabic comma for the first dot).
            foreach (var (typed, what) in new[] { ("192\u060C168.50.184", "the Arabic comma"), (" 192,168,50,184 ", "commas"), ("192\uFF0E168\u3002" + "50\uFF61184", "full-width and ideographic stops") })
            {
                error = OutputConfig.ParseCommand(
                    $@"{{ ""esp32"": {{ ""enabled"": true }}, ""hyperhdr"": {{ ""enabled"": true, ""host"": ""{typed}"", ""port"": 19400 }} }}", null, out cfg);
                Check(error == null && cfg.HyperHdr.Host == "192.168.50.184", $"set-outputs reads {what} in the host as dots ({error ?? cfg.HyperHdr.Host})");
            }
            error = OutputConfig.ParseCommand(@"{ ""esp32"": { ""enabled"": true }, ""hyperhdr"": { ""enabled"": true, ""host"": ""hyperhdr-pc.local"", ""port"": 19400 } }", null, out cfg);
            Check(error == null && cfg.HyperHdr.Host == "hyperhdr-pc.local", "set-outputs takes a host name as it is");
            var lenient = OutputConfig.Parse(@"{ ""hyperhdr"": { ""enabled"": true, ""host"": ""my pc"" } }");
            Check(!lenient.HyperHdr.Enabled && lenient.Warnings.Exists(w => w.Contains("U+0020")),
                "res/ambilight.json: a host with a space turns HyperHDR off with a warning");

            var custom = OutputConfig.Parse(@"{ ""hyperhdr"": { ""imageWidth"": 32, ""imageHeight"": 18 } }").HyperHdr;
            OutputConfig.ParseCommand(OutputsBoth, custom, out cfg);
            Check(cfg.HyperHdr.ImageWidth == 32 && cfg.HyperHdr.ImageHeight == 18, "set-outputs keeps the image size in effect");

            var rejected = new (string json, string expect, string what)[]
            {
                ("{ not json", "not valid JSON", "invalid JSON"),
                ("[]", "JSON object", "not an object"),
                (@"{ ""esp32"": { ""enabled"": true } }", "hyperhdr is missing", "a missing section"),
                (@"{ ""esp32"": true, ""hyperhdr"": { ""enabled"": false, ""host"": """", ""port"": 1 } }", "esp32 must be an object", "a section that isn't an object"),
                (@"{ ""esp32"": {}, ""hyperhdr"": { ""enabled"": false, ""host"": """", ""port"": 1 } }", "esp32.enabled is missing", "a missing enabled"),
                (@"{ ""esp32"": { ""enabled"": 1 }, ""hyperhdr"": { ""enabled"": false, ""host"": """", ""port"": 1 } }", "esp32.enabled must be true or false", "a non-boolean enabled"),
                (@"{ ""esp32"": { ""enabled"": true }, ""hyperhdr"": { ""enabled"": true, ""host"": ""  "", ""port"": 19400 } }", "host is required", "enabled HyperHDR without a host"),
                (@"{ ""esp32"": { ""enabled"": true }, ""hyperhdr"": { ""enabled"": false, ""port"": 19400 } }", "hyperhdr.host is missing", "a missing host"),
                (@"{ ""esp32"": { ""enabled"": true }, ""hyperhdr"": { ""enabled"": true, ""host"": ""192 168.1.5"", ""port"": 19400 } }", "hyperhdr.host has \" \" (U+0020)", "a space inside the host"),
                (@"{ ""esp32"": { ""enabled"": true }, ""hyperhdr"": { ""enabled"": false, ""host"": ""192.168.1.5/"", ""port"": 19400 } }", "hyperhdr.host has \"/\" (U+002F)", "a host with a character it can't have, even while disabled"),
                (@"{ ""esp32"": { ""enabled"": true }, ""hyperhdr"": { ""enabled"": false, ""host"": 5, ""port"": 19400 } }", "hyperhdr.host must be a string", "a non-string host"),
                (@"{ ""esp32"": { ""enabled"": true }, ""hyperhdr"": { ""enabled"": false, ""host"": """" } }", "hyperhdr.port is missing", "a missing port"),
                (@"{ ""esp32"": { ""enabled"": true }, ""hyperhdr"": { ""enabled"": false, ""host"": """", ""port"": 65536 } }", "hyperhdr.port must be an integer 1..65535", "port out of range"),
                (@"{ ""esp32"": { ""enabled"": true }, ""hyperhdr"": { ""enabled"": false, ""host"": """", ""port"": 19400.5 } }", "hyperhdr.port must be an integer", "a fractional port"),
                (@"{ ""esp32"": { ""enabled"": true }, ""hyperhdr"": { ""enabled"": false, ""host"": """", ""port"": 1, ""priority"": 49 } }", "hyperhdr.priority must be an integer 50..250", "priority out of range"),
                (@"{ ""esp32"": { ""enabled"": true }, ""hyperhdr"": { ""enabled"": false, ""host"": """", ""port"": 1, ""imageWidth"": 32 } }", "unknown key hyperhdr.imageWidth", "the image size (not part of the command)"),
                (@"{ ""esp32"": { ""enabled"": true, ""hosts"": [] }, ""hyperhdr"": { ""enabled"": false, ""host"": """", ""port"": 1 } }", "unknown key esp32.hosts", "an unknown key"),
                (@"{ ""esp32"": { ""enabled"": true }, ""hyperhdr"": { ""enabled"": false, ""host"": """", ""port"": 1 }, ""wled"": {} }", "unknown key wled", "an unknown section"),
            };
            foreach (var (json, expect, what) in rejected)
            {
                error = OutputConfig.ParseCommand(json, null, out cfg);
                Check(error != null && error.Contains(expect) && cfg == null, $"set-outputs rejects {what} (\"{expect}\")");
            }
            error = OutputConfig.ParseCommand(@"{ ""esp32"": {}, ""hyperhdr"": { ""enabled"": true, ""host"": """", ""port"": 0 } }", null, out _);
            Check(error != null && error.Contains("esp32.enabled") && error.Contains("hyperhdr.port") && error.Contains("host is required"),
                "set-outputs lists every problem at once");

            // What protocol/ says is a valid payload, the service takes (the other direction of
            // the contract check in CI).
            foreach (var name in new[] { "outputs.json", "outputs.esp32-only.json", "outputs.hyperhdr-only.json" })
            {
                error = OutputConfig.ParseCommand(File.ReadAllText(RepoPath($"protocol/fixtures/service/{name}")), null, out _);
                Check(error == null, $"protocol/fixtures/service/{name} is accepted ({error ?? "ok"})");
            }
            var request = JsonDocument.Parse(File.ReadAllText(RepoPath("protocol/fixtures/service/command-request.set-outputs.json"))).RootElement;
            var target = new FakeTarget();
            var reply = ServiceCommands.Handle(request.GetProperty("id").GetString(), request.GetProperty("command").GetString(),
                request.GetProperty("outputs").GetString(), target);
            Check(Result(reply.Result).ok && reply.Id == "7" && target.Calls.Contains("set-outputs"),
                "protocol/fixtures/service/command-request.set-outputs.json runs and echoes its id");
        }

        // ---------------------------------------------------------------- saved outputs

        private static string TempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "ambilight-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void SavedConfigTests()
        {
            string dir = TempDir();
            string package = RepoPath("tv/service/res/ambilight.json");
            string saved = Path.Combine(dir, "data", "outputs.json");

            var cfg = OutputConfig.LoadEffective(package, saved);
            Check(cfg.Source == OutputSource.Package && cfg.Esp32Enabled && !cfg.HyperHdr.Enabled && cfg.Warnings.Count == 0,
                "no saved outputs → res/ambilight.json, source package");

            var custom = OutputConfig.Parse(@"{ ""hyperhdr"": { ""imageWidth"": 32, ""imageHeight"": 18 } }").HyperHdr;
            OutputConfig.ParseCommand(OutputsBoth, custom, out var set);
            set.Save(saved);   // creates the data directory
            Check(!File.Exists(saved + ".tmp"), "saving leaves no temp file behind");
            var savedKeys = new List<string>();
            foreach (var p in JsonDocument.Parse(File.ReadAllText(saved)).RootElement.GetProperty("hyperhdr").EnumerateObject()) savedKeys.Add(p.Name);
            Check(string.Join(",", savedKeys) == "enabled,host,port,priority", "the saved file holds only the set-outputs keys (no image size; fullFrame only when on, so 1.5.x can still read it)");
            cfg = OutputConfig.LoadEffective(package, saved);
            Check(cfg.Source == OutputSource.Saved && cfg.Esp32Enabled && cfg.HyperHdr.Enabled && cfg.HyperHdr.Host == "192.168.1.50"
                  && cfg.HyperHdr.Port == 19400 && cfg.HyperHdr.Priority == 100 && cfg.Warnings.Count == 0,
                "saved outputs win over res/ambilight.json at the next start");
            Check(cfg.HyperHdr.ImageWidth == 64 && cfg.HyperHdr.ImageHeight == 36,
                "the image size comes from res/ambilight.json, not the size in effect when it was saved");

            // A newer package with another image size: picked up even with saved outputs.
            string newer = Path.Combine(dir, "ambilight.newer.json");
            File.WriteAllText(newer, @"{ ""hyperhdr"": { ""enabled"": false, ""imageWidth"": 48, ""imageHeight"": 27 } }");
            cfg = OutputConfig.LoadEffective(newer, saved);
            Check(cfg.Source == OutputSource.Saved && cfg.HyperHdr.Enabled && cfg.HyperHdr.Host == "192.168.1.50"
                  && cfg.HyperHdr.ImageWidth == 48 && cfg.HyperHdr.ImageHeight == 27 && cfg.Warnings.Count == 0,
                "a newer package's image size applies over saved outputs; the saved target is kept");

            // A saved file from an older version, with the image size in it: loads, the size ignored.
            string old = Path.Combine(dir, "outputs.old.json");
            File.WriteAllText(old, @"{ ""esp32"": { ""enabled"": false }, ""hyperhdr"": { ""enabled"": true, ""host"": ""10.0.0.7"", ""port"": 19401, ""priority"": 120, ""imageWidth"": 32, ""imageHeight"": 18 } }");
            cfg = OutputConfig.LoadEffective(newer, old);
            Check(cfg.Source == OutputSource.Saved && !cfg.Esp32Enabled && cfg.HyperHdr.Enabled && cfg.HyperHdr.Host == "10.0.0.7"
                  && cfg.HyperHdr.Port == 19401 && cfg.HyperHdr.Priority == 120
                  && cfg.HyperHdr.ImageWidth == 48 && cfg.HyperHdr.ImageHeight == 27 && cfg.Warnings.Count == 0,
                "an older saved file with imageWidth / imageHeight loads; those keys are ignored");

            // The package's problems with the image size are still reported over saved outputs,
            // but not its other problems (the saved file replaces those keys).
            string badSize = Path.Combine(dir, "ambilight.bad-size.json");
            File.WriteAllText(badSize, @"{ ""hyperhdr"": { ""enabled"": true, ""imageWidth"": 4 } }");
            cfg = OutputConfig.LoadEffective(badSize, saved);
            Check(cfg.Source == OutputSource.Saved && cfg.HyperHdr.Enabled && cfg.HyperHdr.ImageWidth == 64 && cfg.HyperHdr.ImageHeight == 36
                  && cfg.Warnings.Count == 1 && cfg.Warnings[0].Contains("hyperhdr.imageWidth") && cfg.Warnings[0].Contains("default"),
                "an invalid image size in the package → the default size and one warning, saved outputs kept");
            cfg = OutputConfig.LoadEffective("/nonexistent/ambilight.json", saved);
            Check(cfg.Source == OutputSource.Saved && cfg.HyperHdr.Enabled && cfg.HyperHdr.ImageWidth == 64
                  && cfg.Warnings.Count == 1 && cfg.Warnings[0].Contains("not found") && cfg.Warnings[0].Contains("image size"),
                "no package file → saved outputs with the default image size, reported");

            OutputConfig.ParseCommand(@"{ ""esp32"": { ""enabled"": false }, ""hyperhdr"": { ""enabled"": false, ""host"": ""10.0.0.9"", ""port"": 19444 } }", null, out set);
            set.Save(saved);
            cfg = OutputConfig.LoadEffective(package, saved);
            Check(!cfg.Esp32Enabled && !cfg.HyperHdr.Enabled && cfg.HyperHdr.Host == "10.0.0.9" && cfg.HyperHdr.Port == 19444,
                "saving again replaces the file (both outputs off, the host kept for later)");

            File.WriteAllText(saved, "{\"esp32\":{\"enabled\":tr");
            cfg = OutputConfig.LoadEffective(package, saved);
            Check(cfg.Source == OutputSource.Package && cfg.Esp32Enabled && cfg.Warnings.Count == 1
                  && cfg.Warnings[0].Contains("invalid") && cfg.Warnings[0].Contains("ambilight.json"),
                "a corrupt saved file → res/ambilight.json with a warning");

            File.WriteAllText(saved, @"{ ""esp32"": { ""enabled"": true }, ""hyperhdr"": { ""enabled"": true, ""host"": ""h"", ""port"": 70000 } }");
            cfg = OutputConfig.LoadEffective(package, saved);
            Check(cfg.Source == OutputSource.Package && !cfg.HyperHdr.Enabled && cfg.Warnings.Count == 1 && cfg.Warnings[0].Contains("hyperhdr.port"),
                "an invalid saved file → res/ambilight.json with a warning naming the problem");

            cfg = OutputConfig.LoadEffective("/nonexistent/ambilight.json", saved);
            Check(cfg.Warnings.Count == 2 && cfg.Esp32Enabled, "invalid saved file and no package file → defaults, both reported");

            Directory.Delete(dir, true);
        }

        // ---------------------------------------------------------------- Status panel JSON

        // The launcher (tv/ui/main.js) reads these field names; keep them in sync.
        private static void StatusTests()
        {
            var status = new CaptureStatus();
            JsonElement Json() => JsonDocument.Parse(StatusJson.Build(status.WriteJson)).RootElement;

            var j = Json();
            Check(j.GetProperty("state").GetString() == "waiting" && j.GetProperty("failure").ValueKind == JsonValueKind.Null,
                "status before capture starts: waiting, no failure");

            status.Starting();
            status.Failed(CaptureFailure.Library, "libvideoenhance.so: \"not found\"");
            status.RetryIn(5000);
            j = Json();
            Check(j.GetProperty("state").GetString() == "failed" && j.GetProperty("failure").GetString() == "library", "library failure → state failed, failure library");
            Check(j.GetProperty("error").GetString() == "libvideoenhance.so: \"not found\"", "error text survives JSON escaping");
            Check(j.GetProperty("retryInMs").GetInt64() is > 4000 and <= 5000, "retryInMs counts down from the scheduled retry");
            Check(!j.TryGetProperty("hw", out _) && !j.TryGetProperty("rgb", out _), "no hw / colors before the hardware answered");

            status.Starting();
            status.Hardware(0, 2, 16, 16, 3840, 2160, 20, 20);
            j = Json();
            Check(j.GetProperty("state").GetString() == "starting" && j.GetProperty("failure").ValueKind == JsonValueKind.Null
                  && !j.TryGetProperty("retryInMs", out _), "restart clears the previous failure");
            Check(j.GetProperty("hw").GetProperty("fullW").GetInt32() == 3840 && j.GetProperty("hw").GetProperty("blocks").GetInt32() == 2, "hw condition is reported");

            var frame = DistinctFrame();
            status.Frame(frame, 140, 14, 3, -1);
            j = Json();
            Check(j.GetProperty("state").GetString() == "running" && j.GetProperty("frames").GetInt64() == 1, "first frame → running");
            Check(j.GetProperty("frameMs").GetInt32() == 140 && j.GetProperty("badReads").GetInt32() == 3 && j.GetProperty("lastBadRet").GetInt32() == -1, "frame time and failed reads are reported");
            string rgb = j.GetProperty("rgb").GetString();
            Check(rgb.Length == frame.Rgb.Length * 2 && rgb.Substring(6, 6) == $"{frame.Rgb[3]:X2}{frame.Rgb[4]:X2}{frame.Rgb[5]:X2}", "colors are hex in EdgeFrame order");
            Check(j.GetProperty("h").GetInt32() == 4 && j.GetProperty("v").GetInt32() == 3, "edge counts are reported");

            status.Frame(frame, 140, 14, 0, 0);
            Check(Json().GetProperty("lastBadRet").GetInt32() == -1, "lastBadRet keeps the last error code after a clean frame");

            status.SetPaused(true);
            j = Json();
            Check(j.GetProperty("state").GetString() == "paused" && j.GetProperty("frames").GetInt64() == 2, "paused → state paused, last frame kept");
            status.Frame(frame, 140, 14, 0, 0);   // a frame still in flight when the pause came
            Check(Json().GetProperty("state").GetString() == "paused", "a late frame doesn't end the pause");
            status.Starting();
            status.Failed(CaptureFailure.Hardware, "invalid HW condition");
            status.RetryIn(5000);
            j = Json();
            Check(j.GetProperty("state").GetString() == "paused" && !j.TryGetProperty("retryInMs", out _), "paused hides a failure's retry countdown (no retries while paused)");
            status.SetPaused(false);
            j = Json();
            Check(j.GetProperty("state").GetString() == "failed" && j.TryGetProperty("retryInMs", out _), "unpaused → the real state again");

            var hh = new HyperHdrOutput(OutputConfig.Parse(@"{ ""hyperhdr"": { ""enabled"": true, ""host"": ""10.0.0.5"" } }").HyperHdr, (e, d) => { });
            var hj = JsonDocument.Parse(StatusJson.Build(hh.WriteStatus)).RootElement;
            Check(hj.GetProperty("enabled").GetBoolean() && hj.GetProperty("endpoint").GetString() == "10.0.0.5:19400"
                  && !hj.GetProperty("connected").GetBoolean() && hj.GetProperty("lastError").ValueKind == JsonValueKind.Null,
                "HyperHDR status before connecting");
        }

        // ---------------------------------------------------------------- Whole status reply

        private static string ServiceText(string version, CaptureStatus capture, Action<Utf8JsonWriter> esp32, Action<Utf8JsonWriter> hyperHdr, OutputConfig outputs) =>
            StatusJson.Build(w => StatusJson.WriteService(w, version, capture, esp32, hyperHdr, outputs));

        private static JsonElement ServiceJson(string version, CaptureStatus capture, Action<Utf8JsonWriter> esp32, Action<Utf8JsonWriter> hyperHdr, OutputConfig outputs) =>
            JsonDocument.Parse(ServiceText(version, capture, esp32, hyperHdr, outputs)).RootElement;

        private static void ServiceStatusTests()
        {
            var capture = new CaptureStatus();
            capture.SetPaused(true);
            var badHost = OutputConfig.Parse(@"{ ""esp32"": { ""enabled"": false }, ""hyperhdr"": { ""enabled"": true, ""host"": 5 } }");
            var j = ServiceJson("1.2.3", capture, null, null, badHost);
            Check(j.GetProperty("version").GetString() == "1.2.3", "status carries the package version");
            Check(j.GetProperty("capture").GetProperty("state").GetString() == "paused", "status capture.state is paused");
            Check(!j.GetProperty("esp32").GetProperty("enabled").GetBoolean() && !j.GetProperty("hyperhdr").GetProperty("enabled").GetBoolean(),
                "disabled outputs report enabled: false");
            var warnings = j.GetProperty("configWarnings");
            Check(warnings.GetArrayLength() == 3 && warnings[0].GetString() == "hyperhdr.host must be a string", "config warnings are listed");
            var outputs = j.GetProperty("outputs");
            Check(outputs.GetProperty("source").GetString() == "package" && !outputs.GetProperty("esp32").GetProperty("enabled").GetBoolean()
                  && !outputs.GetProperty("hyperhdr").GetProperty("enabled").GetBoolean() && outputs.GetProperty("hyperhdr").GetProperty("port").GetInt32() == 19400,
                "outputs echoes the settings in effect: an invalid HyperHDR section shows as disabled");

            j = ServiceJson(null, new CaptureStatus(), null, null, OutputConfig.Parse("{}"));
            Check(j.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.Null, "unknown version is null, not missing");
            Check(j.GetProperty("capture").GetProperty("state").GetString() == "waiting", "capture.state starts as waiting");

            OutputConfig.ParseCommand(OutputsBoth, null, out var saved);
            var hh = new HyperHdrOutput(saved.HyperHdr, (e, d) => { });
            j = ServiceJson("1.2.3", new CaptureStatus(), null, hh.WriteStatus, saved);
            Check(j.GetProperty("hyperhdr").GetProperty("endpoint").GetString() == "192.168.1.50:19400", "an enabled output writes its own section");
            outputs = j.GetProperty("outputs");
            Check(outputs.GetProperty("source").GetString() == "saved" && outputs.GetProperty("hyperhdr").GetProperty("host").GetString() == "192.168.1.50"
                  && outputs.GetProperty("hyperhdr").GetProperty("priority").GetInt32() == 100 && !outputs.GetProperty("hyperhdr").TryGetProperty("imageWidth", out _),
                "outputs after set-outputs: source saved, the command's keys only");
            var keys = new List<string>();
            foreach (var p in j.EnumerateObject()) keys.Add(p.Name);
            Check(string.Join(",", keys) == "version,capture,esp32,hyperhdr,outputs,configWarnings", "status sections in order, esp32 / hyperhdr unchanged");
        }

        // ---------------------------------------------------------------- Launcher commands

        private sealed class FakeTarget : ICommandTarget
        {
            public readonly List<string> Calls = new List<string>();
            public Exception Throw;
            public OutputConfig Outputs { get; set; } = OutputConfig.Parse("{}");
            public OutputConfig LastSet;
            private void Call(string name) { if (Throw != null) throw Throw; Calls.Add(name); }
            public void Pause() => Call("pause");
            public void Resume() => Call("resume");
            public void Rediscover() => Call("rediscover");
            public void SetOutputs(OutputConfig outputs) { Call("set-outputs"); LastSet = outputs; Outputs = outputs; }
            public int? LastDelay = -1;   // -1: SetCaptureDelay not called
            public void SetCaptureDelay(int? delayMs) { Call("set-capture"); LastDelay = delayMs; }
        }

        private static (bool ok, JsonElement error) Result(string json)
        {
            var r = JsonDocument.Parse(json).RootElement;
            return (r.GetProperty("ok").GetBoolean(), r.GetProperty("error"));
        }

        private static void CommandTests()
        {
            foreach (var name in new[] { "pause", "resume", "rediscover" })
            {
                var t = new FakeTarget();
                var (ok, error) = Result(ServiceCommands.Execute(name, null, t));
                Check(ok && error.ValueKind == JsonValueKind.Null && t.Calls.Count == 1 && t.Calls[0] == name, $"command {name} → ok, error null, dispatched once");
            }

            var target = new FakeTarget();
            var r = Result(ServiceCommands.Execute("reboot", null, target));
            Check(!r.ok && r.error.GetString().Contains("reboot") && target.Calls.Count == 0, "unknown command → ok false with the name in the error, nothing called");
            r = Result(ServiceCommands.Execute("PAUSE", null, target));
            Check(!r.ok && target.Calls.Count == 0, "command names are case-sensitive");
            r = Result(ServiceCommands.Execute(null, null, target));
            Check(!r.ok && r.error.GetString().Contains("missing"), "missing command → ok false");
            r = Result(ServiceCommands.Execute("", null, target));
            Check(!r.ok && r.error.GetString().Contains("missing"), "empty command → ok false");
            r = Result(ServiceCommands.Execute("pause", OutputsBoth, target));
            Check(r.ok && target.Calls.Count == 1 && target.LastSet == null, "an outputs value on another command is ignored");

            // set-outputs
            target = new FakeTarget { Outputs = OutputConfig.Parse(@"{ ""hyperhdr"": { ""imageWidth"": 32, ""imageHeight"": 18 } }") };
            r = Result(ServiceCommands.Execute("set-outputs", OutputsBoth, target));
            Check(r.ok && target.Calls.Count == 1 && target.LastSet.HyperHdr.Host == "192.168.1.50" && target.LastSet.Source == OutputSource.Saved,
                "set-outputs → ok, the parsed settings handed to the target");
            Check(target.LastSet.HyperHdr.ImageWidth == 32 && target.LastSet.HyperHdr.ImageHeight == 18, "set-outputs keeps the target's image size");
            target = new FakeTarget();
            r = Result(ServiceCommands.Execute("set-outputs", null, target));
            Check(!r.ok && r.error.GetString().Contains("needs \"outputs\"") && target.Calls.Count == 0, "set-outputs without outputs → ok false, nothing applied");
            r = Result(ServiceCommands.Execute("set-outputs", @"{ ""esp32"": { ""enabled"": true }, ""hyperhdr"": { ""enabled"": true, ""host"": """", ""port"": 19400 } }", target));
            Check(!r.ok && r.error.GetString().StartsWith("invalid outputs: ") && r.error.GetString().Contains("host is required") && target.Calls.Count == 0,
                "set-outputs with invalid outputs → ok false with the reason, nothing applied");
            target.Throw = new IOException("No space left on device");
            r = Result(ServiceCommands.Execute("set-outputs", OutputsBoth, target));
            Check(!r.ok && r.error.GetString() == "set-outputs failed: No space left on device", "set-outputs that can't be saved → ok false with the reason");

            // set-capture
            target = new FakeTarget();
            r = Result(ServiceCommands.Execute("set-capture", null, target, @"{ ""delayMs"": 35 }"));
            Check(r.ok && target.Calls.Count == 1 && target.LastDelay == 35, "set-capture → ok, the delay handed to the target");
            r = Result(ServiceCommands.Execute("set-capture", null, target, @"{ ""delayMs"": null }"));
            Check(r.ok && target.Calls.Count == 2 && target.LastDelay == null, "set-capture with delayMs null → back to the default");
            target = new FakeTarget();
            r = Result(ServiceCommands.Execute("set-capture", null, target));
            Check(!r.ok && r.error.GetString().Contains("needs \"capture\"") && target.Calls.Count == 0, "set-capture without capture → ok false, nothing applied");
            r = Result(ServiceCommands.Execute("set-capture", null, target, @"{ ""delayMs"": 5 }"));
            Check(!r.ok && r.error.GetString().StartsWith("invalid capture settings: ") && target.Calls.Count == 0,
                "set-capture with an invalid delay → ok false with the reason, nothing applied");
            r = Result(ServiceCommands.Execute("set-capture", OutputsBoth, target));
            Check(!r.ok && target.LastSet == null, "set-capture doesn't read the outputs value");
            r = Result(ServiceCommands.Execute("pause", null, target, @"{ ""delayMs"": 35 }"));
            Check(r.ok && target.LastDelay == -1, "a capture value on another command is ignored");
            target.Throw = new IOException("No space left on device");
            r = Result(ServiceCommands.Execute("set-capture", null, target, @"{ ""delayMs"": 35 }"));
            Check(!r.ok && r.error.GetString() == "set-capture failed: No space left on device", "set-capture that can't be saved → ok false with the reason");

            target = new FakeTarget { Throw = new InvalidOperationException("capture is not set up") };
            r = Result(ServiceCommands.Execute("pause", null, target));
            Check(!r.ok && r.error.GetString().Contains("capture is not set up"), "a failing command → ok false with the reason");

            Check(ServiceCommands.ResultJson(null) == "{\"ok\":true,\"error\":null}", "result JSON has exactly ok and error");

            // Request ids
            target = new FakeTarget();
            var reply = ServiceCommands.Handle("ui-42", "resume", null, target);
            Check(Result(reply.Result).ok && reply.Id == "ui-42" && target.Calls.Count == 1, "a request id is echoed");
            reply = ServiceCommands.Handle(null, "resume", null, target);
            Check(Result(reply.Result).ok && reply.Id == null && target.Calls.Count == 2, "no request id → none in the reply (older launchers)");
            reply = ServiceCommands.Handle("x", "reboot", null, target);
            Check(!Result(reply.Result).ok && reply.Id == "x", "the id is echoed for a failed command too");
            reply = ServiceCommands.Handle(new string('x', ServiceCommands.MaxIdLength), "resume", null, target);
            Check(Result(reply.Result).ok && reply.Id.Length == 64, "a 64-character id is fine");
            reply = ServiceCommands.Handle(new string('x', ServiceCommands.MaxIdLength + 1), "resume", null, target);
            Check(!Result(reply.Result).ok && reply.Id == null && target.Calls.Count == 3, "a longer id → ok false, not echoed, command not run");

            // What protocol/ says is a valid set-capture request, the service runs.
            var request = JsonDocument.Parse(File.ReadAllText(RepoPath("protocol/fixtures/service/command-request.set-capture.json"))).RootElement;
            target = new FakeTarget();
            reply = ServiceCommands.Handle(request.GetProperty("id").GetString(), request.GetProperty("command").GetString(), null, target,
                request.GetProperty("capture").GetString());
            Check(Result(reply.Result).ok && reply.Id == "9" && target.LastDelay == 35,
                "protocol/fixtures/service/command-request.set-capture.json runs and echoes its id");
        }

        // ---------------------------------------------------------------- Capture settings

        private static void CaptureSettingsTests()
        {
            // This TV's default: the model table, otherwise Config.CaptureDelayMs.
            foreach (var model in new[] { "QE65S90CATXXU", "QN77S90CAEXZA", "GQ55S90CATXZG", "QA83S90CAEXXY" })
            {
                int d = CaptureSettings.DefaultFor(model, out bool fromModel);
                Check(d == 35 && fromModel, $"{model} (S90C) defaults to 35 ms");
            }
            foreach (var model in new[] { "QE65S90HAEXXH", "GQ55S95HFTXZG", "QE55S95BATXXU", "QE50QN92DATXXU", "GQ75Q90TGTXZG", "S90C", "", null })
            {
                int d = CaptureSettings.DefaultFor(model, out bool fromModel);
                Check(d == Config.CaptureDelayMs && d == 20 && !fromModel, $"{model ?? "null"} defaults to 20 ms");
            }

            var s = CaptureSettings.ForModel("QE65S90CATXXU");
            Check(s.DelayMs == 35 && s.Source == CaptureDelaySource.Model && s.SavedDelayMs == null, "an S90C without a saved delay: 35 ms, source model");
            var saved = s.WithDelay(25);
            Check(saved.DelayMs == 25 && saved.Source == CaptureDelaySource.Saved && saved.DefaultDelayMs == 35 && saved.Model == "QE65S90CATXXU",
                "a saved delay wins, the model default stays known");
            Check(saved.WithDelay(null).DelayMs == 35 && saved.WithDelay(null).Source == CaptureDelaySource.Model, "delayMs null goes back to the model default");
            var other = CaptureSettings.ForModel(null);
            Check(other.DelayMs == 20 && other.Source == CaptureDelaySource.Default && other.Model == null, "unknown model: 20 ms, source default");

            // Parse: the command and the saved file.
            string error = CaptureSettings.Parse(@"{ ""delayMs"": 20 }", out int? delay);
            Check(error == null && delay == 20, "delayMs 20 is accepted");
            error = CaptureSettings.Parse(@"{ ""delayMs"": 100 }", out delay);
            Check(error == null && delay == 100, "delayMs 100 is accepted");
            error = CaptureSettings.Parse(@"{ ""delayMs"": null }", out delay);
            Check(error == null && delay == null, "delayMs null is accepted");
            var rejected = new (string json, string expect, string what)[]
            {
                (@"{ ""delayMs"": 19 }", "delayMs must be null or an integer 20..100", "a delay below 20"),
                (@"{ ""delayMs"": 101 }", "delayMs must be null or an integer 20..100", "a delay above 100"),
                (@"{ ""delayMs"": 25.5 }", "delayMs must be null or an integer", "a fractional delay"),
                (@"{ ""delayMs"": ""35"" }", "delayMs must be null or an integer", "a string delay"),
                (@"{}", "delayMs is missing", "a missing delay"),
                (@"{ ""delayMs"": 35, ""points"": 20 }", "unknown key points", "an unknown key"),
                (@"[35]", "must be a JSON object", "an array"),
                (@"{ ""delayMs"": ", "not valid JSON", "broken JSON"),
                (null, "not valid JSON", "no value"),
            };
            foreach (var (json, expect, what) in rejected)
            {
                error = CaptureSettings.Parse(json, out delay);
                Check(error != null && error.Contains(expect) && delay == null, $"set-capture rejects {what} (\"{expect}\")");
            }
            foreach (var name in new[] { "capture.json", "capture.default.json" })
            {
                error = CaptureSettings.Parse(File.ReadAllText(RepoPath($"protocol/fixtures/service/{name}")), out _);
                Check(error == null, $"protocol/fixtures/service/{name} is accepted ({error ?? "ok"})");
            }

            // Saved file: Save / Load round trip, a bad file falls back to the default.
            string dir = TempDir();
            string path = Path.Combine(dir, "capture.json");
            var loaded = CaptureSettings.Load("QE65S90CATXXU", path);
            Check(loaded.DelayMs == 35 && loaded.Source == CaptureDelaySource.Model && loaded.Warnings.Count == 0, "no saved file: the model default, no warning");
            loaded.WithDelay(45).Save(path);
            loaded = CaptureSettings.Load("QE65S90CATXXU", path);
            Check(loaded.DelayMs == 45 && loaded.Source == CaptureDelaySource.Saved && loaded.Warnings.Count == 0, "a saved delay is loaded at the next start");
            Check(!File.Exists(path + ".tmp"), "saving leaves no temp file");
            loaded.WithDelay(null).Save(path);
            Check(File.ReadAllText(path) == "{\"delayMs\":null}", "saving the default writes delayMs null");
            loaded = CaptureSettings.Load("QE65S90CATXXU", path);
            Check(loaded.DelayMs == 35 && loaded.Source == CaptureDelaySource.Model, "a saved null loads as the model default");
            File.WriteAllText(path, @"{ ""delayMs"": 5 }");
            loaded = CaptureSettings.Load(null, path);
            Check(loaded.DelayMs == 20 && loaded.Source == CaptureDelaySource.Default && loaded.Warnings.Count == 1
                  && loaded.Warnings[0].Contains("invalid") && loaded.Warnings[0].Contains("20 ms"), "an invalid saved file is ignored with a warning");
            Directory.Delete(dir, true);

            // Status section, and its warnings after the output ones.
            var j = JsonDocument.Parse(StatusJson.Build(saved.WriteJson)).RootElement;
            var keys = new List<string>();
            foreach (var p in j.EnumerateObject()) keys.Add(p.Name);
            Check(string.Join(",", keys) == "delayMs,source,defaultDelayMs,model", "captureSettings keys in order");
            Check(j.GetProperty("delayMs").GetInt32() == 25 && j.GetProperty("source").GetString() == "saved"
                  && j.GetProperty("defaultDelayMs").GetInt32() == 35 && j.GetProperty("model").GetString() == "QE65S90CATXXU", "captureSettings values");
            Check(JsonDocument.Parse(StatusJson.Build(other.WriteJson)).RootElement.GetProperty("model").ValueKind == JsonValueKind.Null, "unknown model is null");

            var bad = CaptureSettings.Load(null, RepoPath("protocol/fixtures/service/status.json"));
            var status = JsonDocument.Parse(StatusJson.Build(w => StatusJson.WriteService(w, "1.4.0", new CaptureStatus(), null, null,
                OutputConfig.Parse(@"{ ""hyperhdr"": { ""host"": 5 } }"), bad))).RootElement;
            keys.Clear();
            foreach (var p in status.EnumerateObject()) keys.Add(p.Name);
            Check(string.Join(",", keys) == "version,capture,captureSettings,esp32,hyperhdr,outputs,configWarnings", "status sections with captureSettings after capture");
            var warnings = status.GetProperty("configWarnings");
            Check(warnings.GetArrayLength() == 2 && warnings[0].GetString() == "hyperhdr.host must be a string" && warnings[1].GetString().Contains("capture settings"),
                "capture settings warnings follow the output ones");

            // A running capture switches to a new delay with its next frame.
            var cs = new CaptureStatus();
            cs.Hardware(0, 2, 16, 16, 3840, 2160, 20, 20);
            cs.Delay(35);
            Check(JsonDocument.Parse(StatusJson.Build(cs.WriteJson)).RootElement.GetProperty("hw").GetProperty("delayMs").GetInt32() == 35, "hw.delayMs follows a new delay");
        }

        // ---------------------------------------------------------------- Capture loop

        private static bool WaitFor(Func<bool> condition, int timeoutMs = 3000)
        {
            long deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                if (condition()) return true;
                Thread.Sleep(10);
            }
            return condition();
        }

        private static void CaptureLoopTests()
        {
            var logs = new List<string>();
            Action<string, string> log = (e, d) => { lock (logs) logs.Add(e); };

            // A fake capture: runs until cancelled, or fails right away while fail != 0.
            var status = new CaptureStatus();
            string State() => JsonDocument.Parse(StatusJson.Build(status.WriteJson)).RootElement.GetProperty("state").GetString();
            int runs = 0, active = 0, fail = 0;
            CaptureLoop.RunCapture run = token =>
            {
                Interlocked.Increment(ref runs);
                status.Starting();
                if (Volatile.Read(ref fail) != 0) { status.Failed(CaptureFailure.Library, "no library"); return false; }
                Interlocked.Increment(ref active);
                token.WaitHandle.WaitOne();
                Interlocked.Decrement(ref active);
                return true;
            };

            using (var loop = new CaptureLoop(run, status, log, 50, new[] { 100 }))
            {
                loop.Start();
                Check(WaitFor(() => Volatile.Read(ref active) == 1) && Volatile.Read(ref runs) == 1, "capture starts after the start delay");

                loop.Pause();
                Check(loop.IsPaused && State() == "paused", "pause → state paused right away");
                Check(WaitFor(() => Volatile.Read(ref active) == 0), "pause stops the running capture");
                Thread.Sleep(300);
                Check(Volatile.Read(ref runs) == 1, "paused capture is not started again");

                loop.Restart();
                Check(WaitFor(() => Volatile.Read(ref active) == 1) && Volatile.Read(ref runs) == 2 && !loop.IsPaused && State() == "starting",
                    "resume starts capture again right away");

                Volatile.Write(ref fail, 1);
                loop.Restart();   // re-init: this run fails, then retries every 100 ms
                Check(WaitFor(() => Volatile.Read(ref runs) >= 5), "a failed capture is retried after the backoff");
                lock (logs) Check(logs.Contains("CaptureRetry"), "retries are logged");

                loop.Pause();
                Thread.Sleep(50);   // a retry that was already running finishes
                int pausedRuns = Volatile.Read(ref runs);
                Thread.Sleep(400);
                Check(Volatile.Read(ref runs) == pausedRuns && State() == "paused", "no retries while paused");

                Volatile.Write(ref fail, 0);
                loop.Restart();
                Check(WaitFor(() => Volatile.Read(ref active) == 1), "resume after failures starts capture");
            }
            Check(WaitFor(() => Volatile.Read(ref active) == 0), "Dispose stops capture");
            int disposedRuns = Volatile.Read(ref runs);
            Thread.Sleep(200);
            Check(Volatile.Read(ref runs) == disposedRuns, "nothing runs after Dispose");

            // Restart (AppControl start / resume) skips a pending retry delay.
            var status2 = new CaptureStatus();
            int runs2 = 0;
            using (var loop = new CaptureLoop(token => { Interlocked.Increment(ref runs2); return false; }, status2, log, 0, new[] { 60_000 }))
            {
                loop.Start();
                Check(WaitFor(() => Volatile.Read(ref runs2) == 1), "first run without start delay");
                Thread.Sleep(100);
                Check(Volatile.Read(ref runs2) == 1, "next retry waits for the backoff");
                loop.Restart();
                Check(WaitFor(() => Volatile.Read(ref runs2) == 2, 1000), "restart skips the retry delay");
            }

            // An exception from capture is treated like a failure: reported and retried.
            var status3 = new CaptureStatus();
            int runs3 = 0;
            using (var loop = new CaptureLoop(token =>
            {
                if (Interlocked.Increment(ref runs3) == 1) throw new InvalidOperationException("boom");
                token.WaitHandle.WaitOne();
                return true;
            }, status3, log, 0, new[] { 50 }))
            {
                loop.Start();
                Check(WaitFor(() => Volatile.Read(ref runs3) == 2), "a capture that throws is retried");
                var j = JsonDocument.Parse(StatusJson.Build(status3.WriteJson)).RootElement;
                Check(j.GetProperty("state").GetString() == "failed" && j.GetProperty("failure").ValueKind == JsonValueKind.Null
                      && j.GetProperty("error").GetString().Contains("boom"), "…and reported as failed with no failure kind");
            }
        }

        // ---------------------------------------------------------------- Samples for flatc

        private static void WriteSamples(string dir)
        {
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, "register.bin"), HyperHdrProtocol.EncodeRegister("Tizen Ambilight", 150));
            var rgb = EdgeImage.Render(DistinctFrame(), 16, 9);
            File.WriteAllBytes(Path.Combine(dir, "image.bin"), HyperHdrProtocol.EncodeRawImage(rgb, 16, 9));
            Console.WriteLine($"wrote {dir}/register.bin and {dir}/image.bin");
        }

        // ---------------------------------------------------------------- Contract samples

        // The reply bundle StatusPort.OnMessage sends for a command, as JSON ({key: value}):
        // "result", plus "id" when ServiceCommands.Handle echoes one.
        private static string ReplyBundle((string Result, string Id) reply) => StatusJson.Build(w =>
        {
            w.WriteStartObject();
            w.WriteString("result", reply.Result);
            if (reply.Id != null) w.WriteString("id", reply.Id);
            w.WriteEndObject();
        });

        // The service's real JSON, built by the service's own code, for CI to validate against
        // protocol/schemas (protocol/scripts/validate.mjs; see .github/workflows/build.yml):
        //   status.*.json          service/status          (the "status" value of a status reply)
        //   command-result.*.json  service/command-result  (the "result" value of a command reply)
        //   command-reply.*.json   service/command-reply   (the whole command reply bundle)
        private static void WriteContractSamples(string dir)
        {
            Directory.CreateDirectory(dir);
            foreach (var old in Directory.GetFiles(dir, "*.json")) File.Delete(old);
            var written = new List<string>();
            void Write(string name, string json)
            {
                File.WriteAllText(Path.Combine(dir, name), json);
                written.Add(name);
            }
            Action<string, string> quiet = (e, d) => { };

            var package = OutputConfig.Load(RepoPath("tv/service/res/ambilight.json"));
            OutputConfig.ParseCommand(OutputsBoth, package.HyperHdr, out var saved);
            var discovery = new Discovery(null);   // not started: no hosts
            using var esp32 = new Esp32Output(discovery, quiet);
            esp32.Send(DistinctFrame());           // no hosts: nothing is sent

            // ---- status
            Write("status.waiting.json", ServiceText("1.2.0", new CaptureStatus(), esp32.WriteStatus, null, package));
            Write("status.version-null.json", ServiceText(null, new CaptureStatus(), esp32.WriteStatus, null, package));
            foreach (var (name, settings) in new[] {
                ("status.capture-default.json", CaptureSettings.ForModel(null)),
                ("status.capture-model.json", CaptureSettings.ForModel("QE65S90CATXXU")),
                ("status.capture-saved.json", CaptureSettings.ForModel("QE50QN92DATXXU").WithDelay(30)),
                ("status.capture-bad-saved.json", CaptureSettings.Load("QE50QN92DATXXU", RepoPath("protocol/fixtures/service/status.json"))),
            })
                Write(name, StatusJson.Build(w => StatusJson.WriteService(w, "1.4.0", new CaptureStatus(), esp32.WriteStatus, null, package, settings)));

            var running = new CaptureStatus();
            running.Starting();
            running.Hardware(0, 2, 16, 16, 3840, 2160, 20, 20);
            running.Frame(DistinctFrame(), 140, 14, 1, -5);
            using (var hh = new HyperHdrOutput(saved.HyperHdr, quiet))   // not started: not connected
                Write("status.running.json", ServiceText("1.2.0", running, esp32.WriteStatus, hh.WriteStatus, saved));

            running.SetPaused(true);
            var invalidPort = OutputConfig.Parse(@"{ ""esp32"": { ""enabled"": false }, ""hyperhdr"": { ""enabled"": true, ""host"": ""10.0.0.5"", ""port"": 70000 } }");
            Write("status.paused.json", ServiceText("1.2.0", running, null, null, invalidPort));
            Write("status.sources.json", SourcesStatusSample(esp32.WriteStatus, package));

            var failed = new CaptureStatus();
            failed.Starting();
            failed.Failed(CaptureFailure.Symbols, "ppi_ve_get_rgb_measure_condition: undefined symbol");
            failed.RetryIn(10_000);
            // HyperHDR enabled but nobody listening: the status carries the connection error.
            var refusedConfig = OutputConfig.Parse(@"{ ""hyperhdr"": { ""enabled"": true, ""host"": ""127.0.0.1"", ""port"": 9 } }");
            using (var refused = new HyperHdrOutput(refusedConfig.HyperHdr, quiet))
            {
                refused.Start();
                Check(WaitFor(() => JsonDocument.Parse(StatusJson.Build(refused.WriteStatus)).RootElement.GetProperty("lastError").ValueKind == JsonValueKind.String, 5000),
                    "contract: HyperHDR without a server reports lastError");
                Write("status.failed.json", ServiceText("1.2.0", failed, esp32.WriteStatus, refused.WriteStatus, refusedConfig));
            }

            // outputs: saved / package / package after a bad saved file, through LoadEffective
            string tmp = TempDir();
            string savedPath = Path.Combine(tmp, "outputs.json");
            string packagePath = RepoPath("tv/service/res/ambilight.json");
            Write("status.outputs-package.json", ServiceText("1.2.0", new CaptureStatus(), esp32.WriteStatus, null, OutputConfig.LoadEffective(packagePath, savedPath)));
            saved.Save(savedPath);
            var loaded = OutputConfig.LoadEffective(packagePath, savedPath);
            using (var hh = new HyperHdrOutput(loaded.HyperHdr, quiet))
            {
                Write("status.outputs-saved.json", ServiceText("1.2.0", new CaptureStatus(), esp32.WriteStatus, hh.WriteStatus, loaded));
                // HyperHDR getting the video's full frame (#74).
                var feed = new HyperHdrFeed(_ => { }, () => true, () => false, quiet) { FullFrame = true };
                for (long t = 0; t <= 600; t += 100) feed.OnPicture(Pic(100), CaptureSources.VideoPlane, 1000, t);
                Write("status.full-frame.json", ServiceText("1.6.0", new CaptureStatus(), esp32.WriteStatus, w => hh.WriteStatus(w, x => feed.WriteJson(x, 650)), loaded));
            }
            File.WriteAllText(savedPath, "{ \"esp32\": ");
            Write("status.outputs-package-fallback.json", ServiceText("1.2.0", new CaptureStatus(), esp32.WriteStatus, null, OutputConfig.LoadEffective(packagePath, savedPath)));
            Directory.Delete(tmp, true);
            discovery.Dispose();

            // ---- command results and replies
            var target = new FakeTarget();
            Write("command-result.ok.json", ServiceCommands.Execute("pause", null, target));
            Write("command-result.set-outputs.json", ServiceCommands.Execute("set-outputs", OutputsBoth, target));
            Write("command-result.unknown.json", ServiceCommands.Execute("reboot", null, target));
            Write("command-result.missing.json", ServiceCommands.Execute(null, null, target));
            Write("command-result.no-outputs.json", ServiceCommands.Execute("set-outputs", null, target));
            Write("command-result.invalid-outputs.json", ServiceCommands.Execute("set-outputs", "{\"esp32\":{\"enabled\":\"yes\"}}", target));
            Write("command-result.set-capture.json", ServiceCommands.Execute("set-capture", null, target, "{\"delayMs\":35}"));
            Write("command-result.invalid-capture.json", ServiceCommands.Execute("set-capture", null, target, "{\"delayMs\":5}"));
            Write("command-result.failed.json", ServiceCommands.Execute("pause", null, new FakeTarget { Throw = new InvalidOperationException("capture is not set up") }));

            Write("command-reply.json", ReplyBundle(ServiceCommands.Handle(null, "resume", null, target)));
            Write("command-reply.with-id.json", ReplyBundle(ServiceCommands.Handle("ui-1730459000123-4", "resume", null, target)));
            Write("command-reply.set-outputs-with-id.json", ReplyBundle(ServiceCommands.Handle("7", "set-outputs", OutputsBoth, target)));
            Write("command-reply.set-capture-with-id.json", ReplyBundle(ServiceCommands.Handle("9", "set-capture", null, target, "{\"delayMs\":null}")));
            Write("command-reply.error-with-id.json", ReplyBundle(ServiceCommands.Handle("8", "set-outputs", "[]", target)));
            Write("command-reply.id-too-long.json", ReplyBundle(ServiceCommands.Handle(new string('x', ServiceCommands.MaxIdLength + 1), "resume", null, target)));

            Console.WriteLine($"wrote {written.Count} contract samples to {dir}: {string.Join(", ", written)}");
        }

        // ---------------------------------------------------------------- End to end

        private static int EndToEnd(string host, int port, int httpPort)
        {
            var settings = OutputConfig.Parse($@"{{ ""hyperhdr"": {{ ""enabled"": true, ""host"": ""{host}"", ""port"": {port}, ""priority"": 150 }} }}").HyperHdr;
            var log = new List<string>();
            using var output = new HyperHdrOutput(settings, (e, d) => { lock (log) log.Add($"{e}: {d}"); Console.WriteLine($"[log] {e}: {d}"); });
            output.Start();

            // ~7 fps for 6 s, colors cycling so HyperHDR sees changing input.
            for (int i = 0; i < 42; i++)
            {
                var rgb = new byte[2 * (4 + 3) * 3];
                for (int k = 0; k < rgb.Length; k += 3) { rgb[k] = (byte)(i * 6); rgb[k + 1] = 80; rgb[k + 2] = (byte)(255 - i * 6); }
                output.Offer(new EdgeFrame(4, 3, rgb));
                Thread.Sleep(140);
            }

            Check(output.IsConnected, "still connected after 6 s of streaming");
            Check(output.RepliesReceived >= 30, $"HyperHDR replied to the register + images (replies={output.RepliesReceived})");
            lock (log) Check(!log.Exists(l => l.StartsWith("HyperHdrReplyError")), "no error replies from HyperHDR");

            // The full frame (#74): 160×90 pictures and 64×36 edges in turn on one connection.
            // HyperHDR must take the image size changing between messages.
            long before = output.RepliesReceived;
            for (int i = 0; i < 40; i++)
            {
                if (i % 10 < 5)
                {
                    var pixels = new byte[160 * 90 * 3];
                    for (int k = 0; k < pixels.Length; k += 3) { pixels[k] = (byte)(i * 6); pixels[k + 1] = (byte)(k / 3 % 160); pixels[k + 2] = 40; }
                    output.Offer(HyperHdrImage.Of(new PictureFrame(160, 90, pixels)));
                }
                else
                {
                    var rgb = new byte[2 * (4 + 3) * 3];
                    for (int k = 0; k < rgb.Length; k += 3) { rgb[k] = 40; rgb[k + 1] = (byte)(i * 6); rgb[k + 2] = 200; }
                    output.Offer(new EdgeFrame(4, 3, rgb));
                }
                Thread.Sleep(100);
            }
            Check(output.IsConnected && output.RepliesReceived >= before + 30, $"pictures and edges of different sizes on one connection get replies (replies {output.RepliesReceived - before} of 40)");
            lock (log) Check(!log.Exists(l => l.StartsWith("HyperHdrReplyError")), "no error replies when the image size changes");

            // Ask HyperHDR whether our source is registered, while still connected.
            string info = "";
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                var resp = http.PostAsync($"http://{host}:{httpPort}/json-rpc",
                    new StringContent(@"{""command"":""serverinfo""}", Encoding.UTF8, "application/json")).Result;
                info = resp.Content.ReadAsStringAsync().Result;
            }
            catch (Exception ex) { info = "request failed: " + ex.Message; }
            bool listed = info.Contains("Tizen Ambilight");
            Check(listed, "serverinfo lists the 'Tizen Ambilight' source");
            if (!listed) Console.WriteLine(info.Length > 2000 ? info.Substring(0, 2000) : info);

            // Failure handling, driven by shell commands from CI (skipped when not set).
            string pause = Environment.GetEnvironmentVariable("HH_PAUSE");
            string resume = Environment.GetEnvironmentVariable("HH_RESUME");
            string kill = Environment.GetEnvironmentVariable("HH_KILL");
            string start = Environment.GetEnvironmentVariable("HH_START");
            if (pause != null && resume != null && kill != null && start != null)
            {
                // Frozen server: the socket stays open but nothing answers — like a host that
                // lost power. Only the reply-based liveness check can notice this.
                Shell(pause);
                bool dropped = StreamUntil(output, () => !output.IsConnected, 10_000);
                Check(dropped, "frozen server is detected by the liveness check");
                lock (log) Check(log.Exists(l => l.StartsWith("HyperHdrDisconnected") && l.Contains("no reply")), "disconnect reason is 'no reply'");
                Shell(resume);
                Check(StreamUntil(output, () => output.IsConnected && output.RepliesReceived > 3, 20_000), "reconnects and gets replies after the server resumes");

                // Server restart: the connection closes; the output must reconnect on its own.
                Shell(kill);
                Check(StreamUntil(output, () => !output.IsConnected, 10_000), "closed connection is detected");
                Shell(start);
                Check(StreamUntil(output, () => output.IsConnected && output.RepliesReceived > 3, 40_000), "reconnects after the server restarts");
            }

            Console.WriteLine(_failures == 0 ? "E2E PASSED" : $"E2E: {_failures} FAILURE(S)");
            return _failures == 0 ? 0 : 1;
        }

        // Keeps offering frames at ~7 fps until the condition holds or the timeout expires.
        private static bool StreamUntil(HyperHdrOutput output, Func<bool> condition, int timeoutMs)
        {
            long deadline = Environment.TickCount64 + timeoutMs;
            var rgb = new byte[2 * (4 + 3) * 3];
            while (Environment.TickCount64 < deadline)
            {
                if (condition()) return true;
                output.Offer(new EdgeFrame(4, 3, rgb));
                Thread.Sleep(140);
            }
            return condition();
        }

        private static void Shell(string command)
        {
            Console.WriteLine($"$ {command}");
            using var p = System.Diagnostics.Process.Start("bash", new[] { "-c", command });
            p.WaitForExit();
        }
    }
}
