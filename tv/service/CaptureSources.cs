using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace Service
{
    // Which captures run (res/ambilight.json "captureBackend"; not in the launcher's settings).
    //   Auto        the hardware capture; the video plane joins it at once on a TV without the
    //               hardware capture, or when the hardware capture has had no picture for 10 s
    //               (not ready, failing), and runs next to it, FrameArbiter picking whose frames
    //               go out. Once the hardware capture has been chosen for 30 s the video plane
    //               steps back (paused) until it is needed again. A TV whose hardware capture
    //               starts within 10 s of the first try never loads the video plane.
    //   Parallel    both from the start (to measure running both on a TV that has both);
    //   Ppi         the hardware capture only, as before the video plane existed;
    //   VideoPlane  the video plane only, to try it on a TV that has the hardware capture.
    enum CaptureBackend { Auto, Parallel, Ppi, VideoPlane, Screen }

    // One way to capture the screen edges (strategy): the hardware capture, the video plane, the
    // screen capture, a fake in the tests. Run has CaptureLoop.RunCapture's contract: runs until the token is
    // cancelled (true) or capture fails (false, with the failure in status); every frame goes to
    // onFrame and to status, status.Frame first.
    interface ICaptureSource
    {
        string Name { get; }
        // How long FrameArbiter keeps this source after its last picture, and whether that grows
        // with the time between its pictures (a capture with a frame time of its own).
        int StaleMs { get; }
        bool AdaptiveStale { get; }
        bool Run(Action<EdgeFrame> onFrame, CaptureStatus status, CancellationToken token);
    }

    // Runs the captures of a mode side by side (facade over their loops and the arbiter): each
    // source on its own CaptureLoop thread with its own CaptureStatus, its frames to FrameArbiter,
    // which decides what reaches the outputs; a timer ticks the arbiter, starts sources that wait
    // for their turn and steps them back when a better one has been chosen for leaveAfterMs.
    // Pause / Restart / Dispose apply to every active source. A source the TV lacks (library or
    // symbols missing) is not retried, not even on Restart: the process can't gain it.
    //
    // Status: the "capture" object is the primary source's, with "backend" its name, plus
    // "sources" with every source's state. Primary: the chosen one; with none chosen the
    // best-ranked running one (the video plane showing "no picture" while the launcher is on
    // screen), then the best-ranked started one the TV has (failing and retrying); when the TV
    // has none, the best-ranked started one after the hardware capture (on a TV without it, the
    // video plane's error says what it needs, a Partner certificate; the screen capture's, if it
    // was tried too, is in "sources").
    //
    // Tizen-independent (the sources are passed in), so it is unit-tested in CI.
    sealed class CaptureSources : IDisposable
    {
        public const string Ppi = "ppi", VideoPlane = "videoPlane", Screen = "screen";

        private readonly ICaptureSource[] _sources;
        private readonly CaptureStatus[] _status;
        private readonly CaptureLoop[] _loops;
        private readonly int[] _joinAfterMs;    // start once better sources had no picture this long; 0: at once, always on
        private readonly bool[] _standby;       // started, then stepped back (its loop paused) while a better one works
        private readonly long[] _betterSince;   // a better source chosen continuously since; -1: not now
        private readonly Func<bool>[] _pinned;  // Pin: while true, the source runs whatever the better ones do
        private readonly int _leaveAfterMs;
        private readonly FrameArbiter _arbiter;
        private readonly Action<string, string> _log;
        private readonly int _startDelayMs;
        private readonly int _tickMs;
        private readonly object _lock = new object();   // Start / Pause / Restart / Dispose and the tick's starts
        private long _startedAt;
        private bool _paused, _disposed;
        private Timer _tick;

        // sources: best first, each with when it starts (0: with the first; n: once no better
        // source has had a picture for n ms). output gets the frames the arbiter lets through.
        public CaptureSources(IReadOnlyList<(ICaptureSource source, int joinAfterMs)> sources, Action<EdgeFrame> output,
            Action<string, string> log, int startDelayMs, int[] backoffMs, FrameArbiter.Timing timing = null, int tickMs = 100,
            int leaveAfterMs = LeaveAfterMs)
        {
            if (sources == null || sources.Count == 0) throw new ArgumentException("need at least one source", nameof(sources));
            int n = sources.Count;
            _sources = new ICaptureSource[n];
            _status = new CaptureStatus[n];
            _loops = new CaptureLoop[n];
            _joinAfterMs = new int[n];
            _standby = new bool[n];
            _betterSince = new long[n];
            _pinned = new Func<bool>[n];
            _leaveAfterMs = leaveAfterMs;
            var spec = new List<(string, int, bool)>();
            for (int i = 0; i < n; i++)
            {
                _sources[i] = sources[i].source;
                _joinAfterMs[i] = i == 0 ? 0 : sources[i].joinAfterMs;
                _betterSince[i] = -1;
                _status[i] = new CaptureStatus();
                spec.Add((_sources[i].Name, _sources[i].StaleMs, _sources[i].AdaptiveStale));
            }
            _arbiter = new FrameArbiter(spec, output, log, timing);
            _log = log;
            _startDelayMs = startDelayMs;
            _tickMs = tickMs;

            for (int i = 0; i < n; i++)
            {
                int index = i;
                var source = _sources[i];
                var status = _status[i];
                Action<EdgeFrame> offer = frame => _arbiter.Offer(index, frame, status.LastFrameHasPicture, Environment.TickCount64);
                // A failed run drops the source at once; a clean stop (pause, restart, re-init on
                // AppControl start) lets it go stale normally, so a re-init doesn't blank the strip.
                _loops[i] = new CaptureLoop(token =>
                    {
                        bool clean = false;
                        try { return clean = source.Run(offer, status, token); }
                        finally { if (!clean) _arbiter.Lost(index, Environment.TickCount64); }
                    },
                    status, (e, d) => log(e, $"source={source.Name} {d}"), _joinAfterMs[i] == 0 ? startDelayMs : 0, backoffMs, IsFinal);
            }
        }

        // Retrying can't help: the TV doesn't have this capture.
        public static bool IsFinal(CaptureFailure failure) => failure == CaptureFailure.Library || failure == CaptureFailure.Symbols;

        // How long the video plane waits in Auto for the hardware capture to show a picture (longer
        // than its retries right after boot: 1 + 2 + 3 s), and how long the hardware capture must
        // be chosen before the video plane steps back.
        public const int VideoPlaneJoinAfterMs = 10_000;
        public const int LeaveAfterMs = 30_000;
        // A joinAfterMs for a source that starts only when every better source is gone from this TV
        // (failed for good), never because they have no picture.
        public const int WhenBetterGone = int.MaxValue;

        // The sources of a mode, best first: the hardware capture (it sees protected video, menus and
        // the launcher too, after the TV's own picture processing), the video plane, the screen
        // capture (tested on one model only). Parallel runs the first two side by side, for
        // measuring; the screen capture never runs where a better capture exists.
        public static List<(ICaptureSource, int)> ForMode(CaptureBackend mode, ICaptureSource ppi, ICaptureSource videoPlane, ICaptureSource screen)
        {
            switch (mode)
            {
                case CaptureBackend.Ppi: return new List<(ICaptureSource, int)> { (ppi, 0) };
                case CaptureBackend.VideoPlane: return new List<(ICaptureSource, int)> { (videoPlane, 0) };
                case CaptureBackend.Screen: return new List<(ICaptureSource, int)> { (screen, 0) };
                case CaptureBackend.Parallel: return new List<(ICaptureSource, int)> { (ppi, 0), (videoPlane, 0) };
                default: return new List<(ICaptureSource, int)> { (ppi, 0), (videoPlane, VideoPlaneJoinAfterMs), (screen, WhenBetterGone) };
            }
        }

        // Keeps a source running while want() is true, whatever the better ones do: the video plane
        // for HyperHDR's full frame (#74). Checked on every tick (want must be cheap and lock-free):
        // the source starts at once and isn't stepped back; once want() is false the usual rules
        // apply again (it steps back after leaveAfterMs of a better one). False if there is no
        // such source in this mode.
        public bool Pin(string name, Func<bool> want)
        {
            lock (_lock)
                for (int i = 0; i < _sources.Length; i++)
                    if (_sources[i].Name == name) { _pinned[i] = want; return true; }
            return false;
        }

        public bool IsPaused
        {
            get { lock (_lock) return _paused; }
        }

        // The source whose frames go out, or null.
        public string Chosen
        {
            get
            {
                int chosen = _arbiter.Chosen;
                return chosen == FrameArbiter.None ? null : _sources[chosen].Name;
            }
        }

        // Whether a source runs: started and not stepped back (the video plane waits for its turn
        // in Auto).
        public bool IsActive(string name)
        {
            lock (_lock)
                for (int i = 0; i < _sources.Length; i++)
                    if (_sources[i].Name == name) return _loops[i].Started && !_standby[i];
            return false;
        }

        public void Start()
        {
            lock (_lock)
            {
                _startedAt = Environment.TickCount64;
                for (int i = 0; i < _loops.Length; i++)
                    if (_joinAfterMs[i] == 0) StartLoop(i);
                _tick = new Timer(_ => OnTick(), null, _tickMs, _tickMs);
            }
        }

        public void Pause()
        {
            lock (_lock)
            {
                _paused = true;
                _arbiter.Suspend(true, Environment.TickCount64);
                for (int i = 0; i < _loops.Length; i++)
                    if (_loops[i].Started && !_standby[i] && !_status[i].IsFinal) _loops[i].Pause();
            }
        }

        public void Restart()
        {
            lock (_lock)
            {
                _paused = false;
                _arbiter.Suspend(false, Environment.TickCount64);
                // A waiting source counts its JoinAfterMs from now: every run restarts and needs
                // a moment for its first picture.
                _startedAt = Environment.TickCount64 - _startDelayMs;
                for (int i = 0; i < _loops.Length; i++)
                    if (_loops[i].Started && !_standby[i] && !_status[i].IsFinal) _loops[i].Restart();
            }
        }

        // Stops every source first and then waits for them together, so `stop` doesn't exit while
        // one is still in a native call because another was being awaited.
        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                _tick?.Dispose();
                foreach (var loop in _loops) loop.Stop();
            }
            long deadline = Environment.TickCount64 + 3000;
            foreach (var loop in _loops) loop.Join((int)(deadline - Environment.TickCount64));
        }

        // The timer: starts sources whose turn has come and steps back those a better one has
        // replaced, then lets the arbiter notice stale sources and blank. Not while paused: the
        // outputs keep what they had (HyperHDR would otherwise hold its priority with black frames
        // while the lighting is off).
        private void OnTick()
        {
            long now = Environment.TickCount64;
            lock (_lock)
            {
                if (_paused || _disposed) return;
                int chosen = _arbiter.Chosen;
                for (int i = 1; i < _loops.Length; i++)
                {
                    if (_joinAfterMs[i] <= 0) continue;   // always on (Parallel)

                    if (_pinned[i] != null && _pinned[i]())
                    {
                        _betterSince[i] = -1;
                        if (_status[i].IsFinal || (_loops[i].Started && !_standby[i])) continue;
                        if (now < _startedAt + _startDelayMs) continue;   // not before the captures' start delay (boot)
                        _log("CaptureJoin", $"source={_sources[i].Name} pinned");
                        if (_standby[i]) { _standby[i] = false; _loops[i].Restart(); }
                        else StartLoop(i);
                        continue;
                    }

                    if (_loops[i].Started && !_standby[i])
                    {
                        if (chosen == FrameArbiter.None || chosen >= i) { _betterSince[i] = -1; continue; }
                        if (_betterSince[i] < 0) { _betterSince[i] = now; continue; }
                        if (now - _betterSince[i] < _leaveAfterMs || _status[i].IsFinal) continue;
                        _log("CaptureLeave", $"source={_sources[i].Name} {_sources[chosen].Name} chosen for {now - _betterSince[i]} ms");
                        _loops[i].Pause();
                        _standby[i] = true;
                        continue;
                    }

                    // Not started yet, or stepped back: join at once if no better source exists on
                    // this TV, else once they have had no picture for JoinAfterMs (never with
                    // WhenBetterGone).
                    bool betterGone = true;
                    for (int j = 0; j < i && betterGone; j++) betterGone = _loops[j].Started && _status[j].IsFinal;
                    long since = Math.Max(_startedAt + _startDelayMs, _arbiter.LastBetterPictureAt(i));
                    if (!betterGone && (_joinAfterMs[i] == WhenBetterGone || now - since < _joinAfterMs[i])) continue;
                    _log("CaptureJoin", betterGone
                        ? $"source={_sources[i].Name} no better capture on this TV"
                        : $"source={_sources[i].Name} no picture from the better captures for {now - since} ms");
                    _betterSince[i] = -1;
                    if (_standby[i]) { _standby[i] = false; _loops[i].Restart(); }
                    else StartLoop(i);
                }
            }
            _arbiter.Tick(now);
        }

        private void StartLoop(int i) => _loops[i].Start("Capture-" + _sources[i].Name);

        // The status's "capture" object.
        public void WriteJson(Utf8JsonWriter w)
        {
            int chosen = _arbiter.Chosen;
            bool[] started = new bool[_loops.Length], standby = new bool[_loops.Length];
            lock (_lock)
                for (int i = 0; i < _loops.Length; i++) { started[i] = _loops[i].Started; standby[i] = _standby[i]; }

            int primary = chosen;
            for (int i = 0; i < _status.Length && primary == FrameArbiter.None; i++)
                if (started[i] && _status[i].IsRunning) primary = i;
            for (int i = 0; i < _status.Length && primary == FrameArbiter.None; i++)
                if (started[i] && !standby[i] && !_status[i].IsFinal) primary = i;
            for (int i = 1; i < _status.Length && primary == FrameArbiter.None; i++)
                if (started[i]) primary = i;
            if (primary == FrameArbiter.None) primary = 0;

            _status[primary].WriteJson(w, _sources[primary].Name, sw =>
            {
                sw.WriteStartArray("sources");
                for (int i = 0; i < _status.Length; i++)
                    _status[i].WriteSourceJson(sw, _sources[i].Name, i == chosen, standby[i] ? "waiting" : null);
                sw.WriteEndArray();
            });
        }

        // "captureBackend" from res/ambilight.json (comments and trailing commas allowed, like
        // OutputConfig). Missing: Auto. Anything unusable: Auto, with a warning.
        public static CaptureBackend ReadMode(string path, List<string> warnings)
        {
            if (!File.Exists(path)) return CaptureBackend.Auto;
            try
            {
                return ParseMode(File.ReadAllText(path), warnings);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                warnings.Add($"captureBackend: can't read {path} ({ex.Message}) — using auto");
                return CaptureBackend.Auto;
            }
        }

        public static CaptureBackend ParseMode(string json, List<string> warnings)
        {
            try
            {
                using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("captureBackend", out var v))
                    return CaptureBackend.Auto;
                switch (v.ValueKind == JsonValueKind.String ? v.GetString() : null)
                {
                    case "auto": return CaptureBackend.Auto;
                    case "parallel": return CaptureBackend.Parallel;
                    case Ppi: return CaptureBackend.Ppi;
                    case VideoPlane: return CaptureBackend.VideoPlane;
                    case Screen: return CaptureBackend.Screen;
                }
                warnings.Add($@"captureBackend must be ""auto"", ""parallel"", ""{Ppi}"", ""{VideoPlane}"" or ""{Screen}"" — using auto");
                return CaptureBackend.Auto;
            }
            catch (JsonException)
            {
                return CaptureBackend.Auto;   // OutputConfig reports the broken file
            }
        }
    }
}
