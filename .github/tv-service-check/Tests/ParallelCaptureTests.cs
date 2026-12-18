// Tests for running several captures at once: FrameArbiter's choice of source, CaptureLoop's
// final failures, and CaptureSources wiring the two together with the status.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace Service
{
    static partial class Program
    {
        private static void ParallelCaptureTests()
        {
            ArbiterTests();
            FinalFailureTests();
            CaptureSourcesTests();
            ScreenCaptureTests();
            ProcessStatsTests();
        }

        private static EdgeFrame Solid(byte value)
        {
            var rgb = new byte[2 * (4 + 3) * 3];
            for (int i = 0; i < rgb.Length; i++) rgb[i] = value;
            return new EdgeFrame(4, 3, rgb);
        }

        // ---------------------------------------------------------------- FrameArbiter

        private const int HwSrc = 0, PlaneSrc = 1;   // ranked like CaptureSources.ForMode: hardware first

        private static (FrameArbiter arbiter, List<EdgeFrame> sent) Arbiter() =>
            Arbiter(new List<(string, int, bool)> { ("ppi", 1500, true), ("videoPlane", 1000, false) });

        private static (FrameArbiter arbiter, List<EdgeFrame> sent) Arbiter(List<(string, int, bool)> sources)
        {
            var sent = new List<EdgeFrame>();
            return (new FrameArbiter(sources, sent.Add, (e, d) => { }), sent);
        }

        private static void ArbiterTests()
        {
            EdgeFrame a = Solid(100), b = Solid(200), c = Solid(150);

            var (arb, sent) = Arbiter();
            arb.Tick(0);
            Check(sent.Count == 0 && arb.Chosen == FrameArbiter.None, "arbiter: nothing goes out before the first picture (no black either)");

            // The video plane has a picture, the hardware capture not yet (not ready after boot).
            arb.Offer(PlaneSrc, b, true, 0);
            Check(arb.Chosen == PlaneSrc && sent.Count == 1 && ReferenceEquals(sent[0], b), "with nothing chosen, the first source with a picture is taken at once");
            arb.Offer(PlaneSrc, b, true, 100);
            Check(sent.Count == 2, "the chosen source's pictures go out as they arrive");

            arb.Offer(HwSrc, a, true, 200);
            Check(arb.Chosen == PlaneSrc, "one picture of the better-ranked source doesn't take over");
            arb.Tick(900);
            Check(arb.Chosen == PlaneSrc, "… not even after SwitchUpMs: a single stray picture never switches");
            arb.Offer(PlaneSrc, b, true, 950);

            (arb, sent) = Arbiter();
            arb.Offer(PlaneSrc, b, true, 0);
            arb.Offer(HwSrc, a, true, 100);
            arb.Offer(HwSrc, a, true, 400);
            Check(arb.Chosen == PlaneSrc, "the hardware capture waits SwitchUpMs before taking over");
            arb.Offer(HwSrc, c, true, 650);
            Check(arb.Chosen == HwSrc && ReferenceEquals(sent[sent.Count - 1], c), "after 500 ms with pictures it takes over, its picture goes out at once");
            int count = sent.Count;
            arb.Offer(PlaneSrc, b, true, 700);
            Check(sent.Count == count, "frames of the source not chosen don't go out");

            // The hardware capture stops (its run failed): back to the video plane at once.
            arb.Lost(HwSrc, 800);
            Check(arb.Chosen == PlaneSrc && ReferenceEquals(sent[sent.Count - 1], b), "Lost: the source is dropped at once, the next one's last picture goes out");

            // Stale: the video plane stops (DRM) and nothing else has a picture.
            (arb, sent) = Arbiter();
            arb.Offer(PlaneSrc, b, true, 0);
            arb.Offer(PlaneSrc, Solid(0), false, 100);
            arb.Offer(PlaneSrc, Solid(0), false, 400);
            Check(arb.Chosen == PlaneSrc && sent.Count == 1, "\"no picture\" frames (picture = false) never go out and don't refresh the source");
            arb.Tick(900);
            Check(arb.Chosen == PlaneSrc && sent.Count == 1, "a gap shorter than the video plane's StaleMs (1 s) keeps it; the outputs keep the last picture");
            arb.Tick(1100);
            Check(arb.Chosen == FrameArbiter.None && sent.Count == 2 && IsBlack(sent[1]),
                "stale and nothing else: black at once (BlankAfterMs has passed since its last picture)");
            arb.Tick(1200);
            Check(sent.Count == 2, "black isn't repeated before BlankEveryMs");
            arb.Tick(1400);
            Check(sent.Count == 3 && IsBlack(sent[2]), "black is repeated every BlankEveryMs …");
            for (long t = 1500; t <= 6000; t += 100) arb.Tick(t);
            Check(sent.Count <= 3 + 2000 / 300 + 1 && IsBlack(sent[sent.Count - 1]), "… for BlankForMs only, then nothing (the ESP32 fades out, HyperHDR drops us)");
            count = sent.Count;
            arb.Tick(9000);
            Check(sent.Count == count, "no black long after");
            arb.Offer(HwSrc, a, true, 9050);
            Check(arb.Chosen == HwSrc && ReferenceEquals(sent[sent.Count - 1], a), "a picture again goes out at once");

            sent = new List<EdgeFrame>();
            arb = new FrameArbiter(new List<(string, int, bool)> { ("quick", 200, false) }, sent.Add, (e, d) => { });
            arb.Offer(0, b, true, 0);
            arb.Tick(300);
            Check(arb.Chosen == FrameArbiter.None && sent.Count == 1, "a source stale before BlankAfterMs: the outputs keep the last picture at first");
            arb.Tick(600);
            Check(sent.Count == 1, "… until BlankAfterMs (700 ms) after it went out");
            arb.Tick(700);
            Check(sent.Count == 2 && IsBlack(sent[1]), "… then black");

            // A slow hardware capture (long delay, one slot): its stale time follows its frame time.
            (arb, sent) = Arbiter();
            arb.Offer(HwSrc, a, true, 0);
            arb.Offer(HwSrc, a, true, 1400);
            arb.Tick(3100);
            Check(arb.Chosen == HwSrc, "hardware capture at 1.4 s per frame: still valid 1.7 s after its last picture (3 × its frame time)");
            arb.Tick(5700);
            Check(arb.Chosen == FrameArbiter.None, "… and dropped after 3 × its frame time");
            arb.Offer(PlaneSrc, b, true, 6000);
            arb.Offer(PlaneSrc, b, true, 6100);
            arb.Tick(7200);
            Check(arb.Chosen == FrameArbiter.None, "the video plane's stale time doesn't adapt (its gaps aren't its frame time)");
        }

        // ---------------------------------------------------------------- CaptureLoop: final failures

        private static void FinalFailureTests()
        {
            var status = new CaptureStatus();
            var logs = new List<string>();
            int runs = 0;
            CaptureLoop.RunCapture run = token =>
            {
                Interlocked.Increment(ref runs);
                status.Starting();
                status.Failed(CaptureFailure.Symbols, "missing symbols");
                return false;
            };
            using (var loop = new CaptureLoop(run, status, (e, d) => { lock (logs) logs.Add(e); }, 10, new[] { 30 }, CaptureSources.IsFinal))
            {
                loop.Start();
                Check(WaitFor(() => Volatile.Read(ref runs) == 1), "final failure: the first run happens");
                Thread.Sleep(300);
                Check(Volatile.Read(ref runs) == 1 && status.IsFinal, "symbols missing is not retried (it can't change)");
                lock (logs) Check(logs.Contains("CaptureGiveUp") && !logs.Contains("CaptureRetry"), "giving up is logged, no retry is scheduled");
                var j = JsonDocument.Parse(StatusJson.Build(w => status.WriteSourceJson(w, "ppi", false))).RootElement;
                Check(j.GetProperty("state").GetString() == "unavailable", "the source's state is unavailable");
                Check(!JsonDocument.Parse(StatusJson.Build(status.WriteJson)).RootElement.TryGetProperty("retryInMs", out _), "no retryInMs for a failure that isn't retried");

                loop.Restart();
                Check(WaitFor(() => Volatile.Read(ref runs) == 2), "CaptureLoop.Restart still tries it again");
            }

            runs = 0;
            status = new CaptureStatus();
            CaptureLoop.RunCapture hardware = token =>
            {
                Interlocked.Increment(ref runs);
                status.Starting();
                status.Failed(CaptureFailure.Hardware, "not ready");
                return false;
            };
            using (var loop = new CaptureLoop(hardware, status, (e, d) => { }, 10, new[] { 30 }, CaptureSources.IsFinal))
            {
                loop.Start();
                Check(WaitFor(() => Volatile.Read(ref runs) >= 3) && !status.IsFinal, "a hardware failure (not ready) is retried as before");
            }
        }

        // ---------------------------------------------------------------- CaptureSources

        // A capture that gives `frame` every 20 ms while Producing, or fails with `failure` at once.
        private sealed class FakeSource : ICaptureSource
        {
            private readonly EdgeFrame _frame;
            private readonly CaptureFailure _failure;
            public int Runs;
            public volatile bool Producing = true;
            public volatile bool NoPictureFrames;   // while not producing: frames without a picture (the video plane's -1)
            public int InitMs;                       // each run waits this long before its first frame

            public FakeSource(string name, int staleMs, EdgeFrame frame, CaptureFailure failure = CaptureFailure.None)
            {
                Name = name; StaleMs = staleMs; _frame = frame; _failure = failure;
            }

            public string Name { get; }
            public int StaleMs { get; }
            public bool AdaptiveStale => false;

            public bool Run(Action<EdgeFrame> onFrame, CaptureStatus status, CancellationToken token)
            {
                Interlocked.Increment(ref Runs);
                status.Starting();
                if (_failure != CaptureFailure.None) { status.Failed(_failure, "fake failure"); return false; }
                if (InitMs > 0 && token.WaitHandle.WaitOne(InitMs)) return true;
                while (!token.IsCancellationRequested)
                {
                    if (Producing)
                    {
                        status.Frame(_frame, 20, 14, 0, 0);
                        onFrame(_frame);
                    }
                    else if (NoPictureFrames)
                    {
                        var black = new EdgeFrame(_frame.H, _frame.V, new byte[_frame.Rgb.Length]);
                        status.Frame(black, 20, 1, 1, -1);
                        onFrame(black);
                    }
                    token.WaitHandle.WaitOne(20);
                }
                return true;
            }
        }

        private sealed class Sink
        {
            private readonly List<EdgeFrame> _frames = new List<EdgeFrame>();
            public void Add(EdgeFrame f) { lock (_frames) _frames.Add(f); }
            public int Count { get { lock (_frames) return _frames.Count; } }
            public EdgeFrame Last { get { lock (_frames) return _frames.Count == 0 ? null : _frames[_frames.Count - 1]; } }
            public EdgeFrame At(int i) { lock (_frames) return _frames[i]; }
        }

        private static JsonElement CaptureJson(CaptureSources sources) => JsonDocument.Parse(StatusJson.Build(sources.WriteJson)).RootElement;

        private static JsonElement Source(JsonElement capture, string name)
        {
            foreach (var s in capture.GetProperty("sources").EnumerateArray())
                if (s.GetProperty("name").GetString() == name) return s;
            throw new InvalidOperationException($"no source {name}");
        }

        private static CaptureSources Sources(Sink sink, params (ICaptureSource, int)[] sources) =>
            Sources(sink, CaptureSources.LeaveAfterMs, sources);

        private static CaptureSources Sources(Sink sink, int leaveAfterMs, params (ICaptureSource, int)[] sources) =>
            new CaptureSources(new List<(ICaptureSource, int)>(sources), sink.Add, (e, d) => { }, 10, new[] { 30 },
                new FrameArbiter.Timing { SwitchUpMs = 200 }, 20, leaveAfterMs);

        private static void CaptureSourcesTests()
        {
            var ppi = new FakeSource(CaptureSources.Ppi, 300, Solid(100));
            var plane = new FakeSource(CaptureSources.VideoPlane, 300, Solid(200));
            var screen = new FakeSource(CaptureSources.Screen, 300, Solid(50));
            var auto = CaptureSources.ForMode(CaptureBackend.Auto, ppi, plane, screen);
            Check(auto[0].Item1 == ppi && auto[0].Item2 == 0 && auto[1].Item1 == plane && auto[1].Item2 == CaptureSources.VideoPlaneJoinAfterMs,
                "auto: the hardware capture first; the video plane joins after 10 s without its picture");
            var parallel = CaptureSources.ForMode(CaptureBackend.Parallel, ppi, plane, screen);
            Check(parallel.Count == 2 && parallel[0].Item1 == ppi && parallel[1].Item2 == 0, "parallel: both from the start, hardware first");
            Check(CaptureSources.ForMode(CaptureBackend.Ppi, ppi, plane, screen).Count == 1 && CaptureSources.ForMode(CaptureBackend.Ppi, ppi, plane, screen)[0].Item1 == ppi, "ppi: the hardware capture only");
            Check(CaptureSources.ForMode(CaptureBackend.VideoPlane, ppi, plane, screen)[0].Item1 == plane, "videoPlane: the video plane only");

            // A TV whose hardware capture works: the video plane never starts.
            var sink = new Sink();
            ppi = new FakeSource(CaptureSources.Ppi, 300, Solid(100));
            plane = new FakeSource(CaptureSources.VideoPlane, 300, Solid(200));
            using (var sources = Sources(sink, (ppi, 0), (plane, 400)))
            {
                sources.Start();
                Check(WaitFor(() => sink.Count >= 3 && sources.Chosen == CaptureSources.Ppi), "hardware capture works: its frames go out");
                Thread.Sleep(700);
                Check(!sources.IsActive(CaptureSources.VideoPlane) && Volatile.Read(ref plane.Runs) == 0, "… and the video plane is never started");
                var j = CaptureJson(sources);
                Check(j.GetProperty("backend").GetString() == "ppi" && Source(j, "videoPlane").GetProperty("state").GetString() == "waiting", "status: backend ppi, video plane waiting");

                // The hardware capture stops giving pictures: the video plane joins and takes over.
                ppi.Producing = false;
                Check(WaitFor(() => sources.IsActive(CaptureSources.VideoPlane) && sources.Chosen == CaptureSources.VideoPlane && sink.Last?.Rgb[0] == 200),
                    "no hardware picture for joinAfterMs: the video plane starts and its frames go out");
                Check(CaptureJson(sources).GetProperty("backend").GetString() == "videoPlane", "status backend follows the chosen source");

                // The hardware capture is back: it takes over again after SwitchUpMs; the video plane keeps running.
                ppi.Producing = true;
                Check(WaitFor(() => sources.Chosen == CaptureSources.Ppi && sink.Last?.Rgb[0] == 100), "the hardware capture back: it takes over again");
                Check(Source(CaptureJson(sources), "videoPlane").GetProperty("state").GetString() == "running", "the video plane keeps running next to it");

                sources.Pause();
                Check(sources.IsPaused && CaptureJson(sources).GetProperty("state").GetString() == "paused", "pause pauses every running source");
                Thread.Sleep(100);
                int before = sink.Count;
                Thread.Sleep(1500);
                Check(sink.Count == before, "nothing goes out while paused (no black either)");
                sources.Restart();
                Check(WaitFor(() => sink.Count > before) && !sources.IsPaused, "resume restarts every source");
            }

            // The video plane steps back once the hardware capture has been chosen for leaveAfterMs,
            // and comes back when it is needed again.
            sink = new Sink();
            ppi = new FakeSource(CaptureSources.Ppi, 300, Solid(100)) { Producing = false };
            plane = new FakeSource(CaptureSources.VideoPlane, 300, Solid(200));
            using (var sources = Sources(sink, 400, (ppi, 0), (plane, 300)))
            {
                sources.Start();
                Check(WaitFor(() => sources.Chosen == CaptureSources.VideoPlane), "hardware capture silent: the video plane joins");
                ppi.Producing = true;
                Check(WaitFor(() => sources.Chosen == CaptureSources.Ppi), "the hardware capture takes over");
                Check(WaitFor(() => !sources.IsActive(CaptureSources.VideoPlane)), "after leaveAfterMs the video plane steps back");
                var j = CaptureJson(sources);
                Check(Source(j, "videoPlane").GetProperty("state").GetString() == "waiting" && j.GetProperty("backend").GetString() == "ppi",
                    "a stepped-back video plane reads as waiting");
                sources.Pause();
                sources.Restart();
                Thread.Sleep(150);
                Check(!sources.IsActive(CaptureSources.VideoPlane), "resume doesn't wake a stepped-back source");
                ppi.Producing = false;
                Check(WaitFor(() => sources.IsActive(CaptureSources.VideoPlane) && sources.Chosen == CaptureSources.VideoPlane && sink.Last?.Rgb[0] == 200),
                    "the hardware capture silent again: the video plane comes back");
            }

            // A capture that takes a while to re-initialise: resuming and re-init don't flash black.
            sink = new Sink();
            ppi = new FakeSource(CaptureSources.Ppi, 300, Solid(100)) { InitMs = 400 };
            using (var sources = Sources(sink, (ppi, 0)))
            {
                sources.Start();
                Check(WaitFor(() => sink.Count >= 3), "slow-starting capture runs");
                sources.Pause();
                Thread.Sleep(1000);
                int before = sink.Count;
                sources.Restart();
                Check(WaitFor(() => sink.Count > before), "resume: frames again after the re-init");
                bool black = false;
                for (int k = before; k < sink.Count; k++) black |= IsBlack(sink.At(k));
                Check(!black, "resume after a long pause: no black while the capture re-initialises (BlankAfterMs grace)");
                before = sink.Count;
                sources.Restart();   // AppControl start: re-init without a pause
                Check(WaitFor(() => sink.Count > before + 1), "re-init: frames again");
                black = false;
                for (int k = before; k < sink.Count; k++) black |= IsBlack(sink.At(k));
                Check(!black, "re-init: a clean stop doesn't drop the source, so no black");
            }

            // Pause / resume on a TV whose hardware capture works doesn't bring the video plane in.
            sink = new Sink();
            ppi = new FakeSource(CaptureSources.Ppi, 300, Solid(100));
            plane = new FakeSource(CaptureSources.VideoPlane, 300, Solid(200));
            using (var sources = Sources(sink, (ppi, 0), (plane, 400)))
            {
                sources.Start();
                Check(WaitFor(() => sources.Chosen == CaptureSources.Ppi), "hardware capture works");
                Thread.Sleep(600);
                sources.Pause();
                Thread.Sleep(600);
                sources.Restart();
                Thread.Sleep(600);
                Check(!sources.IsActive(CaptureSources.VideoPlane) && Volatile.Read(ref plane.Runs) == 0,
                    "after pause and resume the video plane still isn't started (its 3 s count restarts with the captures)");
            }

            // A TV with no hardware capture: the video plane joins and the status reads like #53's.
            sink = new Sink();
            var noPpi = new FakeSource(CaptureSources.Ppi, 300, Solid(100), CaptureFailure.Symbols);
            plane = new FakeSource(CaptureSources.VideoPlane, 300, Solid(200));
            using (var sources = Sources(sink, (noPpi, 0), (plane, 60_000)))
            {
                sources.Start();
                Check(WaitFor(() => sources.Chosen == CaptureSources.VideoPlane && sink.Last?.Rgb[0] == 200), "no hardware capture: the video plane joins at once (not after joinAfterMs) and its frames go out");
                var j = CaptureJson(sources);
                Check(j.GetProperty("backend").GetString() == "videoPlane" && j.GetProperty("state").GetString() == "running"
                      && Source(j, "ppi").GetProperty("state").GetString() == "unavailable" && Source(j, "videoPlane").GetProperty("chosen").GetBoolean(),
                    "status: backend videoPlane running, ppi unavailable");
                sources.Restart();
                Thread.Sleep(200);
                Check(Volatile.Read(ref noPpi.Runs) == 1, "Restart doesn't retry a capture the TV lacks");
            }

            // Hardware capture not ready (#60, #67) and the video plane running without a picture
            // (the launcher on screen): nothing is chosen; the primary is the running video plane
            // ("no video right now"), and the hardware failure is in sources.
            sink = new Sink();
            var notReady = new FakeSource(CaptureSources.Ppi, 300, Solid(100), CaptureFailure.Hardware);
            plane = new FakeSource(CaptureSources.VideoPlane, 300, Solid(200)) { Producing = false, NoPictureFrames = true };
            using (var sources = Sources(sink, (notReady, 0), (plane, 0)))
            {
                sources.Start();
                Check(WaitFor(() => Volatile.Read(ref plane.Runs) == 1 && Volatile.Read(ref notReady.Runs) >= 2
                                    && CaptureJson(sources).GetProperty("state").GetString() == "running"), "both started");
                var j = CaptureJson(sources);
                Check(sources.Chosen == null && j.GetProperty("backend").GetString() == "videoPlane" && j.GetProperty("badReads").GetInt32() == 1
                      && j.GetProperty("lastBadRet").GetInt32() == -1, "no picture anywhere: the primary is the running video plane, its \"no picture\" frame");
                Check(Source(j, "ppi").GetProperty("failure").GetString() == "hardware" && !Source(j, "videoPlane").GetProperty("picture").GetBoolean(),
                    "sources: the hardware failure, the video plane without a picture");
                Check(sink.Count == 0, "\"no picture\" frames never reach the outputs");
            }

            // A TV with neither (no hardware capture, video plane refused with a Public certificate):
            // the status reports the video plane's error, the one that says what would help.
            var noPlane = new FakeSource(CaptureSources.VideoPlane, 300, Solid(200), CaptureFailure.Library);
            noPpi = new FakeSource(CaptureSources.Ppi, 300, Solid(100), CaptureFailure.Symbols);
            using (var sources = Sources(new Sink(), (noPpi, 0), (noPlane, 60_000)))
            {
                sources.Start();
                Check(WaitFor(() => Volatile.Read(ref noPlane.Runs) == 1 && CaptureJson(sources).GetProperty("backend").GetString() == "videoPlane"),
                    "neither capture: the primary is the video plane, the first one after the hardware capture");
                Check(CaptureJson(sources).GetProperty("failure").GetString() == "library", "… with its library failure");
            }

            // Before Start: every source waiting, the best-ranked one is primary.
            using (var idle = Sources(new Sink(), (ppi, 0), (plane, 300)))
            {
                var j = CaptureJson(idle);
                Check(j.GetProperty("state").GetString() == "waiting" && j.GetProperty("backend").GetString() == "ppi"
                      && j.GetProperty("sources").GetArrayLength() == 2, "before start: waiting, primary is the best-ranked source, both listed");
            }
        }

        // The status of a TV without the hardware capture, the video plane running, for the
        // contract check (status.sources.json).
        private static string SourcesStatusSample(Action<Utf8JsonWriter> esp32, OutputConfig outputs)
        {
            var noPpi = new FakeSource(CaptureSources.Ppi, 1500, Solid(100), CaptureFailure.Symbols);
            var plane = new FakeSource(CaptureSources.VideoPlane, 1000, Solid(200));
            using var sources = Sources(new Sink(), (noPpi, 0), (plane, 0));
            sources.Start();
            WaitFor(() => sources.Chosen == CaptureSources.VideoPlane);
            return StatusJson.Build(w => StatusJson.WriteService(w, "1.5.0", (Action<Utf8JsonWriter>)sources.WriteJson, esp32, null, outputs));
        }

        // ---------------------------------------------------------------- ProcessStats

        private static void ProcessStatsTests()
        {
            Check(ProcessStats.ParseRssKb("Name:\tdotnet\nVmPeak:\t  200000 kB\nVmRSS:\t   51234 kB\nVmHWM:\t 60000 kB\n") == 51234, "/proc/self/status: VmRSS in kB");
            Check(ProcessStats.ParseRssKb("Name:\tx\n") == -1, "no VmRSS: -1");
            // pid (comm with spaces) state ppid … field 14 utime, 15 stime (in ticks).
            Check(ProcessStats.ParseCpuTicks("123 (dotnet launcher) S 1 2 3 4 5 6 7 8 9 10 250 50 0 0 20 0") == 300, "/proc/self/stat: utime + stime after the command name");
            Check(ProcessStats.ParseCpuTicks("garbage") == -1, "unreadable stat: -1");
            Check(ProcessStats.ParseThreadName("4242 (Capture-videoPl) S 1 2 3") == "Capture-videoPl" && ProcessStats.ParseThreadName("1 (a (b)) S") == "a (b)"
                  && ProcessStats.ParseThreadName("garbage") == null, "/proc/self/task/<tid>/stat: the thread name");
            var before = new Dictionary<string, long> { ["Capture-ppi"] = 100, ["HyperHDR sender"] = 50, ["gone"] = 10 };
            var after = new Dictionary<string, long> { ["Capture-ppi"] = 130, ["HyperHDR sender"] = 50, ["Capture-videoPl"] = 600, [".NET TP Worker"] = 2 };
            Check(ProcessStats.BusiestThreads(before, after, 30_000) == "Capture-videoPl 20.0%; Capture-ppi 1.0%",
                "busiest threads: share of one core, busiest first, under 1% and ended threads left out");
            Check(ProcessStats.BusiestThreads(before, after, 0) == "" && ProcessStats.BusiestThreads(before, new Dictionary<string, long>(), 30_000) == "",
                "busiest threads: nothing for no time or no readings");
            var threads = ProcessStats.ReadThreads();
            Check(!OperatingSystem.IsLinux() || (threads.Count > 0 && threads.Values.All(t => t >= 0)), "reads this process's own threads on Linux");
            var stats = ProcessStats.Read();
            Check(!OperatingSystem.IsLinux() || (stats.RssKb > 0 && stats.CpuTicks >= 0), "reads this process's own /proc on Linux");
        }
    }
}
