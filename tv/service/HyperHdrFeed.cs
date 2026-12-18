using System;
using System.Text.Json;

namespace Service
{
    // What HyperHdrOutput sends next: edges (an EdgeFrame, rendered by EdgeImage at Width × Height,
    // or at the configured image size when they are 0) or a picture, sent as it is.
    sealed class HyperHdrImage
    {
        public EdgeFrame Edges { get; private set; }
        public PictureFrame Picture { get; private set; }
        public int Width { get; private set; }
        public int Height { get; private set; }

        public static HyperHdrImage Of(EdgeFrame edges, int width = 0, int height = 0) =>
            new HyperHdrImage { Edges = edges, Width = width, Height = height };

        public static HyperHdrImage Of(PictureFrame picture) =>
            new HyperHdrImage { Picture = picture, Width = picture.Width, Height = picture.Height };
    }

    // Decides what HyperHDR is sent (mediator between the captures and HyperHdrOutput, #74).
    //
    // FullFrame off: every EdgeFrame FrameArbiter sends, at the configured image size, as before.
    // FullFrame on: the pictures of a software capture (the video plane's whole frame, downsampled
    // to 160×90) while they are fresh (younger than the source's stale time); the edges, rendered
    // at 160×90 too so HyperHDR's image size doesn't change, otherwise. ESP32s always get the
    // edges (Service_App.OnFrame); this only decides HyperHDR's image.
    //   - Edges → pictures after SwitchUpMs of pictures without a gap, so one stray frame doesn't
    //     switch; pictures → edges at once, when they stop or go dark.
    //   - Dark check: firmware that returns a black frame for protected video instead of an error.
    //     Pictures that stay dark (MeanRgb ≤ DarkMax) for DarkMs while another capture (the hardware
    //     one) reports a bright frame (mean > BrightMin) newer than the dark start plus LagMs (its
    //     frames come 150–300 ms late) mean the picture is missing: edges. A fade to black, seen
    //     by both, doesn't switch.
    //
    // Threads: OnEdges from FrameArbiter's output (under its lock: arbiter → feed is the only lock
    // order), pictures from a capture thread. The send callback (HyperHdrOutput.Offer) never blocks.
    // Tizen-independent, so it is unit-tested in CI.
    sealed class HyperHdrFeed
    {
        public sealed class Timing
        {
            public int SwitchUpMs = 500;
            public int DarkMs = 1000;
            public int LagMs = 300;
            public int DarkMax = 8;
            public int BrightMin = 24;
        }

        private readonly Action<HyperHdrImage> _send;
        private readonly Func<bool> _connected;
        private readonly Func<bool> _paused;
        private readonly Action<string, string> _log;
        private readonly Timing _t;
        private readonly object _lock = new object();
        private volatile bool _fullFrame;

        // Under _lock.
        private string _pictureSource;
        private int _pictureStaleMs;
        private long _lastPictureAt = -1, _pictureSince = -1, _darkSince = -1, _otherBrightAt = -1;
        private bool _usingPicture;
        private bool _afterDark;   // on the edges because of the dark check: dark pictures restart the 0.5 s wait
        private long _pictures;

        // connected: HyperHDR is connected now (pictures are only made then). paused: the captures
        // are paused (a picture already on its way is dropped).
        public HyperHdrFeed(Action<HyperHdrImage> send, Func<bool> connected, Func<bool> paused, Action<string, string> log, Timing timing = null)
        {
            _send = send;
            _connected = connected;
            _paused = paused;
            _log = log;
            _t = timing ?? new Timing();
        }

        // hyperhdr.fullFrame of the settings in effect.
        public bool FullFrame
        {
            get => _fullFrame;
            set
            {
                if (_fullFrame == value) return;
                _fullFrame = value;
                lock (_lock) { _usingPicture = _afterDark = false; _lastPictureAt = _pictureSince = _darkSince = -1; }
                _log("HyperHdrImage", value ? "full frame on" : "full frame off");
            }
        }

        // Whether a software capture should downsample its frames now.
        public bool Wanted => _fullFrame && _connected();

        // The picture sink of one software capture (its name and stale time).
        public IPictureSink SinkFor(string source, int staleMs) => new Sink(this, source, staleMs);

        public void OnEdges(EdgeFrame frame, string source) => OnEdges(frame, source, Environment.TickCount64);

        internal void OnEdges(EdgeFrame frame, string source, long now)
        {
            if (!_fullFrame)
            {
                _send(HyperHdrImage.Of(frame));
                return;
            }
            lock (_lock)
            {
                if (source != null && source != _pictureSource && Mean(frame) > _t.BrightMin) _otherBrightAt = now;
                if (_usingPicture)
                {
                    if (Fresh(now) && !Mismatch(now)) return;   // HyperHDR keeps getting the pictures
                    Use(false, Fresh(now) ? "dark" : "stale");
                }
                _send(HyperHdrImage.Of(frame, PictureFrame.MaxWidth, PictureFrame.MaxHeight));
            }
        }

        internal void OnPicture(PictureFrame picture, string source, int staleMs, long now)
        {
            if (!_fullFrame || _paused()) return;
            lock (_lock)
            {
                if (source != _pictureSource || _lastPictureAt < 0 || now - _lastPictureAt > staleMs) _pictureSince = now;
                _pictureSource = source;
                _pictureStaleMs = staleMs;
                _lastPictureAt = now;
                if (picture.MeanRgb <= _t.DarkMax) { if (_darkSince < 0) _darkSince = now; }
                else _darkSince = -1;

                bool mismatch = Mismatch(now);
                if (_usingPicture && mismatch) Use(false, "dark");
                // Back from a dark fallback only after SwitchUpMs of pictures that aren't dark.
                if (!_usingPicture && (mismatch || (_afterDark && picture.MeanRgb <= _t.DarkMax))) _pictureSince = now;
                if (!_usingPicture && !mismatch && now - _pictureSince >= _t.SwitchUpMs) Use(true, null);
                if (!_usingPicture) return;
                _send(HyperHdrImage.Of(picture));
                _pictures++;
            }
        }

        // The status's extra hyperhdr fields: fullFrame, image ("picture" / "edges"), why HyperHDR
        // gets the edges with the full frame on, and the pictures sent.
        public void WriteJson(Utf8JsonWriter w) => WriteJson(w, Environment.TickCount64);

        internal void WriteJson(Utf8JsonWriter w, long now)
        {
            bool full = _fullFrame;
            w.WriteBoolean("fullFrame", full);
            if (!full) { w.WriteString("image", "edges"); return; }
            string why = !_connected() ? "disconnected" : null;
            lock (_lock)
            {
                if (why == null && !_usingPicture)
                    why = _lastPictureAt < 0 || now - _lastPictureAt > _pictureStaleMs ? "noPicture" : Mismatch(now) ? "dark" : "starting";
                w.WriteString("image", why == null ? "picture" : "edges");
                if (why != null) w.WriteString("edgesWhy", why);
                w.WriteNumber("pictures", _pictures);
            }
        }

        private bool Fresh(long now) => _lastPictureAt >= 0 && now - _lastPictureAt <= _pictureStaleMs;

        private bool Mismatch(long now) =>
            _darkSince >= 0 && now - _darkSince >= _t.DarkMs && _otherBrightAt > _darkSince + _t.LagMs;

        private void Use(bool picture, string why)
        {
            _usingPicture = picture;
            _afterDark = why == "dark";
            _log("HyperHdrImage", picture ? $"picture from {_pictureSource}" : $"edges ({why})");
        }

        private static int Mean(EdgeFrame frame)
        {
            int sum = 0;
            foreach (byte b in frame.Rgb) sum += b;
            return sum / frame.Rgb.Length;
        }

        private sealed class Sink : IPictureSink
        {
            private readonly HyperHdrFeed _feed;
            private readonly string _source;
            private readonly int _staleMs;

            public Sink(HyperHdrFeed feed, string source, int staleMs) { _feed = feed; _source = source; _staleMs = staleMs; }

            public bool Wanted => _feed.Wanted;
            public void Offer(PictureFrame picture) => _feed.OnPicture(picture, _source, _staleMs, Environment.TickCount64);
        }
    }
}
