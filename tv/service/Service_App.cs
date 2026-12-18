using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Tizen.Applications;
using static System.FormattableString;

namespace Service
{
    class App : ServiceApplication, ICommandTarget
    {
        private Discovery _discovery;
        // Swapped by ApplyOutputs (main thread), read by OnFrame (capture thread).
        private volatile Esp32Output _esp32;
        private volatile HyperHdrOutput _hyperHdr;
        // What HyperHDR gets: the edges, or the video's full frame (hyperhdr.fullFrame, #74).
        private HyperHdrFeed _feed;
        private CaptureBackend _captureMode;
        private OutputConfig _config;   // in effect; main thread only
        // Swapped by set-capture (main thread), read by the capture thread before every frame.
        private volatile CaptureSettings _captureSettings;
        private CaptureSources _capture;
        private System.Threading.Timer _resources;
        private ProcessStats.Sample _lastStats;
        private Dictionary<string, long> _lastThreads = new Dictionary<string, long>();
        // The software capture (TVs without the hardware one); loaded on its first run, capture thread only.
        private StatusPort _statusPort;
        private string _version;   // package version, null if it could not be read
        private static GCLatencyMode _initialGcLatency;

        // Events logged before any log host is known (startup: config, capture init) are
        // kept here and sent once discovery finds one, instead of being dropped.
        private const int MaxPendingLogs = 100;
        private readonly Queue<string> _pendingLogs = new Queue<string>();

        #region Logging

        // Event log: HTTP POST to port 9000 of every discovered host. Only tools/server.py
        // listens there; requests to ESP32s fail silently.
        private void SendLog(string eventName, string extra = null)
        {
            var json = $"{{\"event\":\"{eventName}\",\"app\":\"Service\",\"timestamp\":\"{DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)}\"" +
                       (extra != null ? $",\"data\":{Escape(extra)}" : "") + "}";
            var hosts = _discovery?.Hosts;
            if (hosts == null || hosts.Length == 0)
            {
                lock (_pendingLogs)
                {
                    if (_pendingLogs.Count == MaxPendingLogs) _pendingLogs.Dequeue();
                    _pendingLogs.Enqueue(json);
                }
                return;
            }
            Post(hosts, json);
        }

        private void FlushPendingLogs(string[] hosts)
        {
            if (hosts.Length == 0) return;
            string[] pending;
            lock (_pendingLogs)
            {
                pending = _pendingLogs.ToArray();
                _pendingLogs.Clear();
            }
            foreach (var json in pending) Post(hosts, json);
        }

        // Only called once a host is known, so a TV with no ESP32 or tools/server.py on the
        // network never creates the HttpClient (nor loads System.Net.Http). NoInlining keeps
        // the HTTP types out of the callers.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async void Post(string[] hosts, string json)
        {
            foreach (var host in hosts)
            {
                try
                {
                    using var content = new StringContent(json, Encoding.UTF8, "application/json");
                    await EventLogHttp.Client.PostAsync(Invariant($"http://{host}:{Config.HttpPort}"), content);
                }
                catch (Exception ex) { Console.Error.WriteLine($"[SendLog] {host}: {ex.Message}"); }
            }
        }

        // Created on first use, by the (thread-safe) type initializer.
        private static class EventLogHttp
        {
            public static readonly HttpClient Client = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        }

        private static string Escape(string s)
        {
            return "\"" + s
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\n", "\\n")
                .Replace("\r", "\\r")
                .Replace("\t", "\\t")
                + "\"";
        }

        #endregion

        #region Lifecycle

        protected override void OnCreate()
        {
            base.OnCreate();
            _version = ReadVersion();

            // The launcher's saved outputs (set-outputs) if there are valid ones, otherwise
            // res/ambilight.json from the package.
            var config = OutputConfig.LoadEffective(Path.Combine(DirectoryInfo.Resource, Config.OutputConfigFile), SavedOutputsPath);
            _feed = new HyperHdrFeed(image => _hyperHdr?.Offer(image), () => _hyperHdr?.IsConnected == true,
                () => _capture?.IsPaused == true, (e, d) => SendLog(e, d));
            // The delay saved with set-capture, otherwise this TV model's default.
            _captureSettings = CaptureSettings.Load(ReadModel(), SavedCapturePath);

            // Discovery always runs, whatever the outputs: it finds ESP32s to stream to and
            // tools/server.py instances to send the event log to. It never blocks capture.
            _discovery = new Discovery(hosts =>
            {
                Console.WriteLine($"[Discovery] hosts={string.Join(",", hosts)}");
                FlushPendingLogs(hosts);
                SendLog("DiscoveryHosts", $"hosts={string.Join(",", hosts)}");
            });
            _discovery.Start();

            // Queued until a log host is known (see SendLog), so these aren't lost.
            SendLog("Runtime", Invariant($"version={_version ?? "unknown"} dotnet={Environment.Version} serverGc={GCSettings.IsServerGC} gcLatency={_initialGcLatency}->{GCSettings.LatencyMode} culture={CultureInfo.CurrentCulture.Name} heap={GC.GetTotalMemory(false)}"));
            ApplyOutputs(config);
            LogCaptureSettings(_captureSettings);

            // The launcher's status panel asks here whether capture and the outputs work, and
            // sends its commands (pause / resume / rediscover / set-outputs).
            _statusPort = StatusPort.TryStart(BuildStatusJson, this, (e, d) => SendLog(e, d));

            // The captures of the mode, each on its own thread; FrameArbiter picks whose frames reach
            // the outputs (CaptureSources). In auto the video plane joins only when the hardware
            // capture has no picture. First run after 2 s. Right after the TV boots the video
            // processor often isn't ready yet, so failures are retried quickly at first (1, 2, 3, 5,
            // 10 s), then every 30 s; a capture the TV lacks is not retried.
            var modeWarnings = new List<string>();
            var mode = CaptureSources.ReadMode(Path.Combine(DirectoryInfo.Resource, Config.OutputConfigFile), modeWarnings);
            foreach (var w in modeWarnings) SendLog("ConfigWarning", w);
            SendLog("CaptureBackend", $"mode={mode}");
            Action<string, string> log = (e, d) => SendLog(e, d);
            var sources = CaptureSources.ForMode(mode,
                new PpiSource((e, d) => SendLog(e, $"source={CaptureSources.Ppi} {d}"), () => _captureSettings.DelayMs),
                new VideoPlaneSource(DirectoryInfo.Resource, new CrashGuard(Path.Combine(DirectoryInfo.Data, Config.VideoPlaneGuardFile), _version),
                    _feed.SinkFor(CaptureSources.VideoPlane, VideoPlaneSource.FrameStaleMs),
                    (e, d) => SendLog(e, $"source={CaptureSources.VideoPlane} {d}")),
                new ScreenSource(new CrashGuard(Path.Combine(DirectoryInfo.Data, Config.ScreenCaptureGuardFile), _version),
                    _feed.SinkFor(CaptureSources.Screen, ScreenSource.FrameStaleMs),
                    (e, d) => SendLog(e, $"source={CaptureSources.Screen} {d}")));
            _capture = new CaptureSources(sources, OnFrame, log, 2000, new[] { 1_000, 2_000, 3_000, 5_000, 10_000, 30_000 });
            // The full frame needs the video plane running while HyperHDR is connected, whatever the
            // hardware capture does. The screen capture isn't pinned (tested on one model only), but
            // where it runs anyway (a TV with neither of the others) its pictures are used too.
            _captureMode = mode;
            _capture.Pin(CaptureSources.VideoPlane, () => _feed.Wanted);
            WarnFullFrameWithoutPictures(_config);
            _capture.Start();

            // What the captures cost: memory and CPU of the whole process every 30 s.
            _lastStats = ProcessStats.Read();
            _lastThreads = ProcessStats.ReadThreads();
            _resources = new System.Threading.Timer(_ => LogResources(), null, 30_000, 30_000);
        }

        private void LogResources()
        {
            var now = ProcessStats.Read();
            var threads = ProcessStats.ReadThreads();
            double cpu = ProcessStats.CpuPercent(_lastStats, now);
            string busiest = ProcessStats.BusiestThreads(_lastThreads, threads, now.AtMs - _lastStats.AtMs);
            _lastStats = now;
            _lastThreads = threads;
            var capture = _capture;
            SendLog("Resources", Invariant($"rssKb={now.RssKb} cpu={(cpu < 0 ? "?" : cpu.ToString("0.0", CultureInfo.InvariantCulture))}% heap={GC.GetTotalMemory(false)} chosen={capture?.Chosen ?? "none"} videoPlane={(capture?.IsActive(CaptureSources.VideoPlane) == true ? "active" : "waiting")} threads=[{busiest}]"));
        }

        // The package version from tizen-manifest.xml / config.xml (synced from package.json
        // by scripts/sync-versions.mjs), via app_get_version — needs no privilege.
        private string ReadVersion()
        {
            try
            {
                string version = this.Version;
                if (!string.IsNullOrEmpty(version)) return version;
                SendLog("VersionUnknown", "app_get_version returned no version");
            }
            catch (Exception ex) { SendLog("VersionUnknown", ex.Message); }
            return null;
        }

        // The TV model code (e.g. QE65S90CATXXU), for the model's capture defaults; null if the
        // system info has none.
        private string ReadModel()
        {
            try
            {
                if (Tizen.System.Information.TryGetValue("http://tizen.org/system/model_name", out string model) && !string.IsNullOrEmpty(model))
                    return model;
                SendLog("ModelUnknown", "system info has no model_name");
            }
            catch (Exception ex) { SendLog("ModelUnknown", ex.Message); }
            return null;
        }

        // Reply for the launcher's status panel (StatusPort). Runs on the main thread.
        private string BuildStatusJson()
        {
            var esp32 = _esp32;
            var hyperHdr = _hyperHdr;
            var capture = _capture;
            return StatusJson.Build(w => StatusJson.WriteService(w, _version, capture != null ? (Action<Utf8JsonWriter>)capture.WriteJson : null,
                esp32 != null ? (Action<Utf8JsonWriter>)esp32.WriteStatus : null,
                hyperHdr != null ? (Action<Utf8JsonWriter>)(w => hyperHdr.WriteStatus(w, _feed.WriteJson)) : null,
                _config, _captureSettings));
        }

        // The frames FrameArbiter lets through, one at a time, on a capture or timer thread; must
        // not block. The outputs can be swapped by set-outputs meanwhile (main thread), hence one
        // read of each field.
        private void OnFrame(EdgeFrame frame)
        {
            _esp32?.Send(frame);        // UDP, non-blocking
            // HyperHDR: these edges or the full frame (HyperHdrFeed); a mailbox, sent on its thread.
            // Called under FrameArbiter's lock, so Chosen is this frame's source (null for black).
            if (_hyperHdr != null) _feed.OnEdges(frame, _capture?.Chosen);
        }

        #endregion

        #region Outputs

        // Where set-outputs saves the outputs; read at the next start (OutputConfig.LoadEffective).
        private string SavedOutputsPath => Path.Combine(DirectoryInfo.Data, Config.SavedOutputsFile);

        // Starts and stops the outputs to match next, without restarting the service: at
        // startup and for set-outputs, on the main thread. An output whose settings don't
        // change keeps running (and keeps its counters and connection).
        private void ApplyOutputs(OutputConfig next)
        {
            Action<string, string> log = (e, d) => SendLog(e, d);

            if (next.Esp32Enabled && _esp32 == null) _esp32 = new Esp32Output(_discovery, log);
            else if (!next.Esp32Enabled && _esp32 != null)
            {
                var old = _esp32;
                _esp32 = null;
                old.Dispose();   // instant; a frame being sent right now is dropped
            }

            var oldHyperHdr = _hyperHdr;
            if (!(next.HyperHdr.Enabled && oldHyperHdr != null && oldHyperHdr.Settings.SameAs(next.HyperHdr)))
            {
                // Google.FlatBuffers is loaded only when HyperHdrProtocol is first used, on the
                // HyperHDR sender thread — so only once HyperHDR is enabled.
                HyperHdrOutput started = null;
                if (next.HyperHdr.Enabled)
                {
                    started = new HyperHdrOutput(next.HyperHdr, log);
                    started.Start();
                }
                _hyperHdr = started;
                // Closing the socket releases our priority in HyperHDR. Dispose waits for the
                // sender thread (up to a connect timeout), so not on the main thread: the
                // command's reply must not wait for it.
                if (oldHyperHdr != null)
                {
                    Task.Run(() =>
                    {
                        try { oldHyperHdr.Dispose(); }
                        catch (Exception ex) { SendLog("HyperHdrStopError", ex.Message); }
                    });
                }
            }

            _config = next;
            _feed.FullFrame = next.HyperHdr.Enabled && next.HyperHdr.FullFrame;
            if (_capture != null) WarnFullFrameWithoutPictures(next);
            var hyperHdr = _hyperHdr;
            SendLog("Config", $"source={(next.Source == OutputSource.Saved ? "saved" : "package")} esp32={next.Esp32Enabled} hyperhdr={(hyperHdr != null ? hyperHdr.Endpoint : "off")}");
            foreach (var warning in next.Warnings) SendLog("ConfigWarning", warning);
        }

        // captureBackend "ppi" runs no software capture, so there are no pictures for the full frame.
        private void WarnFullFrameWithoutPictures(OutputConfig config)
        {
            if (config.HyperHdr.Enabled && config.HyperHdr.FullFrame && _captureMode == CaptureBackend.Ppi)
                SendLog("ConfigWarning", "hyperhdr.fullFrame needs a software capture, and captureBackend ppi runs none: HyperHDR gets the edges");
        }

        OutputConfig ICommandTarget.Outputs => _config;

        // set-outputs: saved first, so ok:true means both applied and kept for the next start;
        // if saving fails, nothing changes.
        void ICommandTarget.SetOutputs(OutputConfig outputs)
        {
            outputs.Save(SavedOutputsPath);
            ApplyOutputs(outputs);
        }

        #endregion

        #region Capture settings

        // Where set-capture saves the delay; read at the next start (CaptureSettings.Load).
        private string SavedCapturePath => Path.Combine(DirectoryInfo.Data, Config.SavedCaptureFile);

        private void LogCaptureSettings(CaptureSettings s)
        {
            SendLog("CaptureSettings", Invariant($"model={s.Model ?? "unknown"} delay={s.DelayMs}ms source={s.Source.ToString().ToLowerInvariant()} default={s.DefaultDelayMs}ms"));
            foreach (var warning in s.Warnings) SendLog("ConfigWarning", warning);
        }

        // set-capture: saved first, so ok:true means both applied and kept for the next start;
        // if saving fails, nothing changes. The capture thread picks the delay up with its next
        // frame; a pause stays a pause.
        void ICommandTarget.SetCaptureDelay(int? delayMs)
        {
            var next = _captureSettings.WithDelay(delayMs);
            next.Save(SavedCapturePath);
            _captureSettings = next;
            LogCaptureSettings(next);
        }

        #endregion

        #region Commands and app control

        // Launcher commands (StatusPort → ServiceCommands), on the main thread.
        void ICommandTarget.Pause() => (_capture ?? throw new InvalidOperationException("capture is not set up")).Pause();
        void ICommandTarget.Resume() => (_capture ?? throw new InvalidOperationException("capture is not set up")).Restart();
        void ICommandTarget.Rediscover() => (_discovery ?? throw new InvalidOperationException("discovery is not running")).TriggerNow();

        protected override void OnAppControlReceived(AppControlReceivedEventArgs e)
        {
            base.OnAppControlReceived(e);
            string command = "unknown";
            try { if (e.ReceivedAppControl.ExtraData.TryGet("command", out string c)) command = c; } catch { }

            if (command == "stop") { _resources?.Dispose(); _capture?.Dispose(); Exit(); }
            else if (command == "start")
            {
                // The service is already running (it starts with the TV, or this launch just
                // created it). Refresh everything instead of waiting for scheduled retries:
                // probe for hosts (e.g. a new controller or server.py), reconnect HyperHDR, and
                // re-initialise capture so it re-reads the hardware condition. Also ends a pause.
                _discovery?.TriggerNow();
                _hyperHdr?.ReconnectNow();
                _capture?.Restart();
            }
        }

        protected override void OnTerminate()
        {
            _resources?.Dispose();
            _capture?.Dispose();
            _statusPort?.Dispose();
            _hyperHdr?.Dispose();
            _esp32?.Dispose();
            _discovery?.Dispose();
            base.OnTerminate();
        }

        static void Main(string[] args)
        {
            // Blocking instead of background (concurrent) full GCs: no background GC thread and
            // no extra memory while one runs; the heap is tiny, so the pauses don't matter.
            // Set here rather than in Service.csproj: Tizen's dotnet-launcher starts the runtime
            // itself and does not read Service.runtimeconfig.json (docs/ARCHITECTURE.md, Memory).
            _initialGcLatency = GCSettings.LatencyMode;
            GCSettings.LatencyMode = GCLatencyMode.Batch;
            new App().Run(args);
        }

        #endregion
    }
}
