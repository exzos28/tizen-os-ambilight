using System;
using System.Collections.Generic;

namespace Service
{
    // Decides which capture source's frames reach the outputs when several run at once
    // (CaptureSources). Sources are ranked: the first is preferred whenever it has a picture.
    //
    //   - A source is valid while its last picture is younger than its stale time: StaleMs, or
    //     for a source with a frame time of its own (the hardware capture: delay × batches, up to
    //     1.5 s with one slot) 3 × the time between its last two pictures if that is longer. Frames offered with picture = false (every read
    //     failed: the video plane's "no picture" frames) never count as a picture. A source whose
    //     run ended (Lost) is invalid at once.
    //   - Falling back to a worse-ranked source happens at once. Moving up to a better-ranked one
    //     needs it to be valid for SwitchUpMs with at least two pictures and a recent one, so a
    //     single stray picture can't take over.
    //   - The chosen source's pictures go out as they arrive; on a switch the new source's last
    //     picture goes out at once. With no valid source the outputs keep the last picture;
    //     BlankAfterMs after it they get black, repeated every BlankEveryMs for BlankForMs, then
    //     nothing (the ESP32 fades out by itself; HyperHDR drops our priority).
    //
    // Offer and Lost come from the sources' capture threads, Tick from a timer. Everything,
    // including the output call (non-blocking; Esp32Output.Send is not thread-safe), happens
    // under one lock, so frames reach the outputs one at a time and in the order decided.
    // Tizen-independent, so it is unit-tested in CI.
    sealed class FrameArbiter
    {
        public sealed class Timing
        {
            public int SwitchUpMs = 500;
            public int BlankAfterMs = 700;
            public int BlankEveryMs = 300;
            public int BlankForMs = 2000;
        }

        public const int None = -1;

        private sealed class Source
        {
            public string Name;
            public int StaleMs;
            public bool Adaptive;          // StaleMs grows with the time between pictures
            public EdgeFrame Picture;
            public long PictureAt = long.MinValue / 2;
            public long SeenAt = long.MinValue / 2;   // last picture ever; Lost doesn't clear it
            public long Interval;          // between the last two pictures
            public bool Valid;
            public long ValidSince;
            public int PicturesSinceValid;
        }

        private readonly object _lock = new object();
        private readonly Source[] _sources;
        private readonly Action<EdgeFrame> _output;
        private readonly Action<string, string> _log;
        private readonly Timing _timing;

        private int _chosen = None;
        private bool _suspended;         // paused: the choice is kept up to date, nothing goes out
        private long _lastPictureOutAt;
        private long _blankSince = -1;   // black is going out since then; -1: not blanking
        private long _lastBlackAt;
        private EdgeFrame _black;

        // An interval longer than this was a gap, not the source's frame time.
        private const int MaxIntervalMs = 3000;

        // sources: name, StaleMs and whether it adapts to the frame time, best first.
        public FrameArbiter(IReadOnlyList<(string name, int staleMs, bool adaptive)> sources, Action<EdgeFrame> output,
            Action<string, string> log, Timing timing = null)
        {
            if (sources == null || sources.Count == 0) throw new ArgumentException("need at least one source", nameof(sources));
            _sources = new Source[sources.Count];
            for (int i = 0; i < sources.Count; i++)
                _sources[i] = new Source { Name = sources[i].name, StaleMs = sources[i].staleMs, Adaptive = sources[i].adaptive };
            _output = output;
            _log = log;
            _timing = timing ?? new Timing();
        }

        // The source whose pictures go out, or None.
        public int Chosen
        {
            get { lock (_lock) return _chosen; }
        }

        // While suspended (the captures are paused) nothing goes out, not even the switch to another
        // source when the first one stops; the outputs keep what they had. Resuming (also a re-init
        // without a pause) gives the captures BlankAfterMs for their first picture before black.
        public void Suspend(bool suspended, long now)
        {
            lock (_lock)
            {
                _suspended = suspended;
                if (!suspended) _lastPictureOutAt = now;
            }
        }

        // When the newest picture of any source ranked better than `source` arrived, even if its
        // run has ended since (long.MinValue / 2 if none ever did).
        public long LastBetterPictureAt(int source)
        {
            lock (_lock)
            {
                long at = long.MinValue / 2;
                for (int i = 0; i < source; i++) at = Math.Max(at, _sources[i].SeenAt);
                return at;
            }
        }

        public void Offer(int source, EdgeFrame frame, bool picture, long now)
        {
            lock (_lock)
            {
                var s = _sources[source];
                if (picture)
                {
                    long gap = now - s.PictureAt;
                    s.Interval = s.Adaptive && s.Picture != null && gap <= MaxIntervalMs ? gap : 0;
                    s.Picture = frame;
                    s.PictureAt = now;
                    s.SeenAt = now;
                    s.PicturesSinceValid++;
                }
                if (Decide(now)) SendChosen(now);
                else if (picture && source == _chosen) Send(frame, now);
            }
        }

        // The source's run failed: it has no picture any more.
        public void Lost(int source, long now)
        {
            lock (_lock)
            {
                var s = _sources[source];
                s.Picture = null;
                s.PictureAt = long.MinValue / 2;
                s.Interval = 0;
                if (Decide(now)) SendChosen(now);
            }
        }

        // Every ~100 ms: notices sources that went stale and blanks the strip without a picture.
        public void Tick(long now)
        {
            lock (_lock)
            {
                bool switched = Decide(now);
                if (_chosen != None)
                {
                    if (switched) SendChosen(now);
                    return;
                }
                if (_suspended || _black == null || now - _lastPictureOutAt < _timing.BlankAfterMs) return;
                if (_blankSince < 0) _blankSince = now;
                else if (now - _blankSince > _timing.BlankForMs || now - _lastBlackAt < _timing.BlankEveryMs) return;
                _lastBlackAt = now;
                _output(_black);
            }
        }

        // Re-evaluates the choice; true if it changed. Called under _lock.
        private bool Decide(long now)
        {
            int best = None;
            for (int i = 0; i < _sources.Length; i++)
            {
                var s = _sources[i];
                bool valid = s.Picture != null && now - s.PictureAt <= StaleMs(s);
                if (valid && !s.Valid)
                {
                    s.ValidSince = now;
                    s.PicturesSinceValid = 1;
                }
                s.Valid = valid;
                if (valid && best == None) best = i;
            }

            int next = _chosen;
            if (_chosen == None || !_sources[_chosen].Valid) next = best;   // fall back (or recover) at once
            else if (best != None && best < _chosen && Settled(_sources[best], now)) next = best;
            if (next == _chosen) return false;

            _log?.Invoke("CaptureSource", next == None
                ? $"{_sources[_chosen].Name} -> none (no picture)"
                : $"{(_chosen == None ? "none" : _sources[_chosen].Name)} -> {_sources[next].Name}");
            _chosen = next;
            return true;
        }

        // A better-ranked source may take over: valid for SwitchUpMs, more than one picture in
        // that time, and the last one recent.
        private bool Settled(Source s, long now) =>
            now - s.ValidSince >= _timing.SwitchUpMs && s.PicturesSinceValid >= 2 && now - s.PictureAt <= StaleMs(s) / 2;

        private static long StaleMs(Source s) => s.Adaptive ? Math.Max(s.StaleMs, 3 * s.Interval) : s.StaleMs;

        private void SendChosen(long now)
        {
            if (_chosen != None) Send(_sources[_chosen].Picture, now);
        }

        private void Send(EdgeFrame frame, long now)
        {
            if (_suspended) return;
            _lastPictureOutAt = now;
            _blankSince = -1;
            if (_black == null || _black.H != frame.H || _black.V != frame.V)
                _black = new EdgeFrame(frame.H, frame.V, new byte[frame.Rgb.Length]);
            _output(frame);
        }
    }
}
