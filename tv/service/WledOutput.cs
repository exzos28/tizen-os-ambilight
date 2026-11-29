using System;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using static System.FormattableString;
using P = Service.LedPipeline;

namespace Service
{
    // Drives a WLED controller (https://kno.wled.ge) with the screen edge colors.
    //
    // The TV does everything the ESP32 firmware used to: the LED layout (LightSettings), the
    // color pipeline (LedPipeline: smoothing, saturation, scene cuts, white balance, gamma, dark
    // threshold), brightness, the static color of plain mode, the identify blink and the
    // calibration preview. WLED only displays the result: finished RGB per LED, in strip order,
    // over DDP (UDP port 4048, https://kno.wled.ge/interfaces/ddp/).
    //
    // Threads: Offer() (capture thread) drops the newest frame in a mailbox; the "Wled" thread
    // runs the pipeline every TickMs, sends a DDP frame when the output changed (and at least
    // every KeepAliveMs, so WLED stays in realtime mode), and switches WLED on and off over its
    // JSON API (POST /json/state) when the lighting goes dark: with nothing streamed, WLED would
    // fall back to its own effect after its realtime timeout. Settings, identify and preview
    // come from the main thread through volatile fields.
    sealed class WledOutput : IDisposable
    {
        public const int DdpPort = 4048;
        public const int TickMs = 20;
        public const int KeepAliveMs = 1000;
        public const int AutoOffTimeoutMs = 5000;    // no frames this long: fade to dark
        public const int IdentifyBlinks = 3;
        public const int IdentifyDurationMs = 2000;
        public const int PreviewMs = 10_000;
        private const int DdpMaxDataBytes = 1440;    // 480 RGB pixels per packet
        private const int DarkSettledMs = 1500;      // fully dark this long: switch WLED off

        private readonly WledFinder _finder;
        private readonly Action<string, string> _log;
        private readonly UdpClient _udp = new UdpClient();
        private readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        private readonly Thread _thread;
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        private volatile LightSettings _settings;
        private EdgeFrame _mailbox;                  // Interlocked.Exchange
        private long _identifyUntil;                 // _clock ms; 0 = none
        private long _identifyStart;
        private volatile LightSettings _preview;     // layout shown by the preview, null = none
        private long _previewUntil;

        // Output thread only.
        private P.LedState[] _state = Array.Empty<P.LedState>();
        private P.Rgb[] _target = Array.Empty<P.Rgb>();
        private byte[] _out = Array.Empty<byte>();
        private byte[] _sent = Array.Empty<byte>();
        private byte[] _packet = new byte[10 + DdpMaxDataBytes];
        private byte _seq;
        private byte _prevAvgLuma;
        private bool _fadeIn = true;
        private bool _autoOff = true;
        private long _lastFrameAt = -AutoOffTimeoutMs;
        private long _lastSendAt = -KeepAliveMs;
        private long _lastTick;
        private long _darkSince = -1;
        private bool? _wledOn;                       // what we last told WLED; null = unknown
        private LightSettings _lutFor;
        private P.OutputLut _lut;
        private string _sentTo;

        // Status / metrics.
        private long _framesIn;
        private long _framesSent;
        private int _failures;
        private volatile string _lastError;
        private long _lastFrameInAt = -1;
        private volatile int _configRev = new Random().Next(1, int.MaxValue / 2);

        public WledOutput(WledFinder finder, LightSettings settings, Action<string, string> log)
        {
            _finder = finder;
            _settings = settings;
            _log = log;
            _thread = new Thread(Loop) { IsBackground = true, Name = "Wled" };
        }

        public void Start() => _thread.Start();

        public LightSettings Settings => _settings;
        public int ConfigRev => _configRev;

        // Main thread: new settings take effect on the next tick.
        public void SetSettings(LightSettings s)
        {
            _settings = s;
            Interlocked.Increment(ref _configRev);
        }

        public void Identify()
        {
            long now = _clock.ElapsedMilliseconds;
            Interlocked.Exchange(ref _identifyStart, now);
            Interlocked.Exchange(ref _identifyUntil, now + IdentifyDurationMs);
        }

        public void Preview(LightSettings layout)
        {
            _preview = layout;
            Interlocked.Exchange(ref _previewUntil, _clock.ElapsedMilliseconds + PreviewMs);
        }

        // Capture thread, never blocks.
        public void Offer(EdgeFrame frame)
        {
            Interlocked.Exchange(ref _mailbox, frame);
            Interlocked.Increment(ref _framesIn);
            Interlocked.Exchange(ref _lastFrameInAt, _clock.ElapsedMilliseconds);
        }

        // ------------------------------------------------------------------ loop

        private void Loop()
        {
            _lastTick = _clock.ElapsedMilliseconds;
            while (!_stop.IsCancellationRequested)
            {
                try { Tick(); }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                    if (Interlocked.Increment(ref _failures) % 30 == 1) _log("WledError", ex.ToString());
                }
                _stop.Token.WaitHandle.WaitOne(TickMs);
            }
        }

        private void Tick()
        {
            long now = _clock.ElapsedMilliseconds;
            int dt = (int)Math.Max(1, now - _lastTick);
            _lastTick = now;
            var s = _settings;
            string host = _finder.Host;

            // A new frame is always taken from the mailbox, so the target stays current.
            var frame = Interlocked.Exchange(ref _mailbox, null);

            bool identifying = now < Interlocked.Read(ref _identifyUntil);
            var preview = now < Interlocked.Read(ref _previewUntil) ? _preview : null;
            if (preview == null && _preview != null) { _preview = null; ResetSmoothing(); }

            int n;
            bool dark;
            if (identifying)
            {
                // Every LED of the layout (and of a running preview): white, dark, white, …
                n = Math.Max(s.NumLeds, preview?.NumLeds ?? 0);
                Ensure(n);
                long elapsed = now - Interlocked.Read(ref _identifyStart);
                int slot = (int)(elapsed * (2 * IdentifyBlinks) / IdentifyDurationMs);
                byte v = slot % 2 == 0 ? (byte)255 : (byte)0;
                for (int i = 0; i < n * 3; i++) _out[i] = v;
                dark = false;
            }
            else if (preview != null)
            {
                n = preview.NumLeds;
                Ensure(n);
                DrawPreview(preview);
                dark = false;
            }
            else if (!s.Power)
            {
                n = s.NumLeds;
                Ensure(n);
                Array.Clear(_out, 0, n * 3);
                dark = true;
                ResetSmoothing();
            }
            else if (s.LedMode == 0)
            {
                n = s.NumLeds;
                Ensure(n);
                var c = Final(Lut(s), new P.Rgb(s.ColorR, s.ColorG, s.ColorB), s.Brightness, s.BrightnessBoost);
                for (int i = 0; i < n; i++) { _out[3 * i] = c.R; _out[3 * i + 1] = c.G; _out[3 * i + 2] = c.B; }
                dark = c.R == 0 && c.G == 0 && c.B == 0;
                ResetSmoothing();
            }
            else
            {
                n = s.NumLeds;
                Ensure(n);
                if (frame != null) ApplyFrame(frame, s, now);
                if (!_autoOff && now - _lastFrameAt > AutoOffTimeoutMs)
                {
                    // Frames stopped (TV standby, capture paused): fade out, fade the next one in.
                    _autoOff = true;
                    Array.Clear(_target, 0, n);
                    _prevAvgLuma = 0;
                    _fadeIn = true;
                    for (int i = 0; i < n; i++) { _state[i].Path = P.Path.Fade; _state[i].TR = _state[i].TG = _state[i].TB = 0; }
                }
                var lut = Lut(s);
                var a = P.ComputeAlphas(dt, s.SmoothingMs, s.Damping);
                dark = true;
                for (int i = 0; i < n; i++)
                {
                    if (s.SmoothingStyle == 1) P.SpringStep(ref _state[i], dt, a, s.Damping);
                    else P.Step(ref _state[i], _target[i], a);
                    var o = Final(lut, P.Shown(_state[i]), s.Brightness, s.BrightnessBoost);
                    _out[3 * i] = o.R; _out[3 * i + 1] = o.G; _out[3 * i + 2] = o.B;
                    if (o.R != 0 || o.G != 0 || o.B != 0) dark = false;
                }
            }

            if (host == null) return;
            if (host != _sentTo) { _sentTo = host; _wledOn = null; _sent = Array.Empty<byte>(); }

            // The setting only changes what is switched on and off: the controller or segment 0.
            bool firstSeg = s.WledFirstSegment;

            // Dark long enough: WLED off, so it doesn't fall back to its own effect. Anything
            // to show: WLED on, then stream.
            if (dark)
            {
                if (_darkSince < 0) _darkSince = now;
                if (now - _darkSince < DarkSettledMs) Send(host, n, now);
                else if (_wledOn != false) { Send(host, n, now, force: true); SetWledOn(host, false, firstSeg); }
                return;
            }
            _darkSince = -1;
            if (_wledOn != true) SetWledOn(host, true, firstSeg);
            Send(host, n, now);
        }

        private void ApplyFrame(EdgeFrame frame, LightSettings s, long now)
        {
            int h = frame.H, v = frame.V, count = 2 * (h + v);
            var raw = new P.Rgb[count];
            for (int i = 0; i < count; i++) raw[i] = new P.Rgb(frame.Rgb[3 * i], frame.Rgb[3 * i + 1], frame.Rgb[3 * i + 2]);

            byte avg = P.AverageLuma(raw, count);
            bool cut = P.SceneCut(_prevAvgLuma, avg);
            _prevAvgLuma = avg;

            var ring = new P.Rgb[count];
            P.RingSmooth(raw, ring, count);
            int sat = P.SaturationQ8(s.Saturation);
            for (int i = 0; i < count; i++) ring[i] = P.Saturate(ring[i], sat);

            var sides = new P.Rgb[4][];
            int[] counts = { s.LedTop, s.LedRight, s.LedBottom, s.LedLeft };
            int[] srcOffset = { 0, h, h + v, 2 * h + v };
            int[] srcCount = { h, v, h, v };
            for (int side = 0; side < 4; side++)
            {
                sides[side] = new P.Rgb[counts[side]];
                P.InterpolateSide(ring, srcOffset[side], srcCount[side], sides[side], counts[side]);
            }
            int n = s.NumLeds;
            P.ForEach(s.StartCorner, s.Clockwise, counts, (idx, side, i) => { if (idx < n) _target[idx] = sides[side][i]; });

            var lut = Lut(s);
            for (int i = 0; i < n; i++)
            {
                var t = _target[i];
                P.OnFrame(ref _state[i], t, cut, _fadeIn);
                var sent = Final(lut, t, s.Brightness, s.BrightnessBoost);
                P.DarkThresholdAt(ref _state[i], ref t, Math.Max(sent.R, Math.Max(sent.G, sent.B)), s.DarkThreshold);
                _target[i] = t;
                if (_fadeIn) { _state[i].TR = t.R; _state[i].TG = t.G; _state[i].TB = t.B; }
                else P.SpringFrame(ref _state[i], t);
            }
            _lastFrameAt = now;
            _autoOff = false;
            _fadeIn = false;
        }

        // Each side its own color (top red, right green, bottom yellow, left blue), LED 0 white:
        // shows where the strip starts and which way it runs. Not dimmed or color corrected.
        private void DrawPreview(LightSettings p)
        {
            var colors = new[] { new P.Rgb(255, 0, 0), new P.Rgb(0, 255, 0), new P.Rgb(255, 255, 0), new P.Rgb(0, 0, 255) };
            int[] counts = { p.LedTop, p.LedRight, p.LedBottom, p.LedLeft };
            int n = p.NumLeds;
            P.ForEach(p.StartCorner, p.Clockwise, counts, (idx, side, i) =>
            {
                if (idx >= n) return;
                var c = idx == 0 ? new P.Rgb(255, 255, 255) : colors[side];
                _out[3 * idx] = c.R; _out[3 * idx + 1] = c.G; _out[3 * idx + 2] = c.B;
            });
        }

        private P.OutputLut Lut(LightSettings s)
        {
            if (!ReferenceEquals(s, _lutFor))
            {
                if (_lut == null || _lutFor == null || _lutFor.Gamma != s.Gamma || _lutFor.WbR != s.WbR || _lutFor.WbG != s.WbG || _lutFor.WbB != s.WbB)
                    _lut = new P.OutputLut(s.Gamma, s.WbR, s.WbG, s.WbB);
                _lutFor = s;
            }
            return _lut;
        }

        // What is sent for color c: white balance and gamma (unrounded), × brightness × boost,
        // rounded once. A color that would clip is scaled to its brightest channel (keeps its hue).
        public static P.Rgb Final(P.OutputLut lut, P.Rgb c, int brightness, float boost)
        {
            float f = brightness / 255f * Math.Max(1f, boost);
            float r = lut.RF[c.R] * f, g = lut.GF[c.G] * f, b = lut.BF[c.B] * f;
            float max = Math.Max(r, Math.Max(g, b));
            if (max > 255f) { float k = 255f / max; r *= k; g *= k; b *= k; }
            return new P.Rgb((byte)Math.Min(255, (int)(r + 0.5f)), (byte)Math.Min(255, (int)(g + 0.5f)), (byte)Math.Min(255, (int)(b + 0.5f)));
        }

        // Brightness (0–255) × boost (1–10). A color that would clip is scaled to its brightest
        // channel instead, so boosted colors keep their hue rather than washing out to white.
        public static P.Rgb Scale(P.Rgb c, int brightness, float boost = 1f)
        {
            float f = brightness / 255f * Math.Max(1f, boost);
            if (f >= 0.999f && f <= 1.001f) return c;
            int max = Math.Max(c.R, Math.Max(c.G, c.B));
            if (max == 0) return c;
            if (max * f > 255f) f = 255f / max;
            return new P.Rgb((byte)Math.Min(255, (int)(c.R * f + 0.5f)), (byte)Math.Min(255, (int)(c.G * f + 0.5f)), (byte)Math.Min(255, (int)(c.B * f + 0.5f)));
        }

        private void Ensure(int n)
        {
            if (_state.Length < n)
            {
                Array.Resize(ref _state, n);
                Array.Resize(ref _target, n);
            }
            if (_out.Length != n * 3) _out = new byte[n * 3];
        }

        private void ResetSmoothing()
        {
            Array.Clear(_state, 0, _state.Length);
            Array.Clear(_target, 0, _target.Length);
            _prevAvgLuma = 0;
            _fadeIn = true;
            _autoOff = true;
            _lastFrameAt = -AutoOffTimeoutMs;
        }

        // ------------------------------------------------------------------ network

        // One DDP frame of n LEDs if it changed or the keep-alive is due.
        private void Send(string host, int n, long now, bool force = false)
        {
            int bytes = n * 3;
            bool same = _sent.Length == bytes && _out.AsSpan(0, bytes).SequenceEqual(_sent);
            if (same && !force && now - _lastSendAt < KeepAliveMs) return;
            var endpoint = new IPEndPoint(IPAddress.Parse(host), DdpPort);
            try
            {
                int offset = 0;
                do
                {
                    int len = Math.Min(DdpMaxDataBytes, bytes - offset);
                    bool last = offset + len >= bytes;
                    int size = BuildDdp(_packet, _seq, offset, _out, offset, len, last);
                    _udp.Send(_packet, size, endpoint);
                    offset += len;
                } while (offset < bytes);
                _seq = (byte)(_seq % 15 + 1);
                if (_sent.Length != bytes) _sent = new byte[bytes];
                Buffer.BlockCopy(_out, 0, _sent, 0, bytes);
                _lastSendAt = now;
                Interlocked.Increment(ref _framesSent);
            }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                _lastError = $"{host}: {ex.Message}";
                if (Interlocked.Increment(ref _failures) % 30 == 1)
                    _log("WledSendError", Invariant($"target={host} failures={_failures} err={ex.Message}"));
            }
        }

        // DDP header (10 bytes) + data. Flags: version 1, push on the last packet of a frame.
        // Data type 0x0B: RGB, 8 bits per channel. Destination 1: the default output.
        public static int BuildDdp(byte[] packet, byte seq, int dataOffset, byte[] data, int start, int len, bool push)
        {
            packet[0] = (byte)(0x40 | (push ? 0x01 : 0x00));
            packet[1] = (byte)(seq & 0x0F);
            packet[2] = 0x0B;
            packet[3] = 0x01;
            packet[4] = (byte)(dataOffset >> 24);
            packet[5] = (byte)(dataOffset >> 16);
            packet[6] = (byte)(dataOffset >> 8);
            packet[7] = (byte)dataOffset;
            packet[8] = (byte)(len >> 8);
            packet[9] = (byte)len;
            Buffer.BlockCopy(data, start, packet, 10, len);
            return 10 + len;
        }

        // The body that switches WLED on or off: the whole controller, or (firstSegment) only
        // segment 0. On also switches the controller itself on, or nothing would show.
        public static string PowerBody(bool on, bool firstSegment) =>
            !firstSegment ? (on ? "{\"on\":true}" : "{\"on\":false}")
            : on ? "{\"on\":true,\"seg\":[{\"id\":0,\"on\":true}]}" : "{\"seg\":[{\"id\":0,\"on\":false}]}";

        // POST /json/state with PowerBody. Fire and forget; on failure the state is unknown, so it
        // is sent again on the next tick that needs it (rate limited by the keep-alive).
        private void SetWledOn(string host, bool on, bool firstSegment)
        {
            _wledOn = on;
            Task.Run(async () =>
            {
                try
                {
                    using var content = new StringContent(PowerBody(on, firstSegment), Encoding.UTF8, "application/json");
                    using var res = await _http.PostAsync($"http://{host}/json/state", content, _stop.Token).ConfigureAwait(false);
                    if (!res.IsSuccessStatusCode) throw new HttpRequestException($"HTTP {(int)res.StatusCode}");
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    _lastError = $"{host}: power {(on ? "on" : "off")}: {ex.Message}";
                    await Task.Delay(KeepAliveMs).ConfigureAwait(false);
                    _wledOn = null;
                }
                catch (OperationCanceledException) { }
            });
        }

        // ------------------------------------------------------------------ status

        // Status panel section (the "esp32" key of the service status: the LED controller output).
        public void WriteStatus(Utf8JsonWriter w)
        {
            var found = _finder.Found;
            w.WriteStartObject();
            w.WriteBoolean("enabled", true);
            w.WriteStartArray("hosts");
            if (found != null) w.WriteStringValue(found.Host);
            w.WriteEndArray();
            w.WriteNumber("framesSent", Interlocked.Read(ref _framesSent));
            w.WriteNumber("sendErrors", Volatile.Read(ref _failures));
            w.WriteString("lastError", _lastError);
            w.WriteString("kind", "wled");
            w.WriteBoolean("searching", found == null && _finder.Scanning);
            if (found != null)
            {
                w.WriteString("name", found.Name);
                w.WriteString("version", found.Version);
                w.WriteNumber("wledLeds", found.LedCount);
            }
            // Every WLED on the network, for the launcher to list (the one in use included).
            w.WriteStartArray("found");
            foreach (var c in _finder.All)
            {
                w.WriteStartObject();
                w.WriteString("host", c.Host);
                w.WriteString("name", c.Name);
                w.WriteString("version", c.Version);
                w.WriteNumber("leds", c.LedCount);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }

        // The ESP32 /metrics shape (Esp32Metrics), from what the TV knows.
        public void WriteMetrics(Utf8JsonWriter w)
        {
            long now = _clock.ElapsedMilliseconds;
            long last = Interlocked.Read(ref _lastFrameInAt);
            long heap = GC.GetTotalMemory(false);
            w.WriteStartObject();
            w.WriteNumber("heap_free", 0);
            w.WriteNumber("heap_total", heap);
            w.WriteNumber("heap_min", 0);
            w.WriteNumber("uptime_s", now / 1000);
            w.WriteNumber("cpu_mhz", 0);
            w.WriteNumber("power_w", 0);
            w.WriteBoolean("power_limited", false);
            w.WriteNumber("frames_rx", Interlocked.Read(ref _framesIn));
            w.WriteNumber("last_frame_ms", last < 0 ? 0 : now - last);
            w.WriteNumber("config_rev", _configRev);
            w.WriteEndObject();
        }

        public void Dispose()
        {
            _stop.Cancel();
            if (_thread.IsAlive && _thread != Thread.CurrentThread) _thread.Join(1000);
            _udp.Dispose();
            _http.Dispose();
        }
    }
}
