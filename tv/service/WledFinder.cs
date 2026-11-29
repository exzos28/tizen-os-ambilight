using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Service
{
    // Finds the WLED controller to drive, in the background, and keeps its info current:
    //
    //   - a host set in the settings (wled_host): only that one is checked;
    //   - otherwise every address of the TV's /24 subnet(s) is asked GET /json/info, and the
    //     first answer with "brand": "WLED" is used.
    //
    // Re-checked every RefreshMs (the found host: one request; while none is found: a new scan),
    // so a controller that comes online later or changes its IP is picked up. Capture never waits
    // for it: Host is null until one is found.
    //
    // Every WLED that answers a scan is kept in All, so the launcher can list them and the user
    // can pick another one (saved as wled_host). The subnet is scanned again every ListScanMs,
    // and right away on TriggerNow (Search again), also while a controller is in use.
    sealed class WledFinder : IDisposable
    {
        public const int RefreshMs = 30_000;
        public const int ScanRetryMs = 15_000;
        public const int ListScanMs = 120_000;
        private const int ProbeTimeoutMs = 1500;
        private const int ScanParallelism = 32;
        private const int MissesBeforeLost = 3;

        public sealed class Info
        {
            public string Host;
            public string Name;      // WLED's device name
            public string Version;   // WLED version, e.g. "0.16.0"
            public int LedCount;     // WLED's configured LED count
            public int Rssi;         // dBm, 0 if unknown
            public string Mac;
        }

        private readonly Action<string, string> _log;
        private readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(ProbeTimeoutMs) };
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private volatile string _configured = "";
        private volatile Info _found;
        private volatile bool _scanning;
        private volatile Info[] _all = Array.Empty<Info>();
        private volatile bool _rescan = true;   // scan the subnet on the next pass
        private long _lastScanAt;
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private int _misses;
        private Thread _thread;

        public WledFinder(Action<string, string> log) { _log = log; }

        public Info Found => _found;
        public string Host => _found?.Host;
        public bool Scanning => _scanning;
        // Every WLED the last scan found, lowest address first (the one in use included).
        public Info[] All => _all;

        public void Start(string configuredHost)
        {
            _configured = configuredHost ?? "";
            _thread = new Thread(Loop) { IsBackground = true, Name = "WledFinder" };
            _thread.Start();
        }

        // A new wled_host from the settings ("" = search): checked right away.
        public void SetConfigured(string host)
        {
            host ??= "";
            if (host == _configured) return;
            _configured = host;
            _found = null;
            _misses = 0;
            _wake.Set();
        }

        public void TriggerNow() { _rescan = true; _wake.Set(); }

        private void Loop()
        {
            while (!_stop.IsCancellationRequested)
            {
                int wait = RefreshMs;
                try
                {
                    // The controller in use first (a set address or the one found earlier), so
                    // frames never wait for a scan.
                    string configured = _configured;
                    var current = _found;
                    if (configured.Length > 0)
                    {
                        var info = Probe(configured).GetAwaiter().GetResult();
                        Update(configured, info);
                    }
                    else if (current != null)
                    {
                        var info = Probe(current.Host).GetAwaiter().GetResult();
                        Update(current.Host, info);
                        if (_found == null) _rescan = true;   // lost it: scan right away
                    }

                    // The list of every controller: scanned now and then, whatever is in use.
                    if (_rescan || _found == null || _clock.ElapsedMilliseconds - _lastScanAt >= ListScanMs)
                    {
                        _rescan = false;
                        _scanning = true;
                        var all = Scan().GetAwaiter().GetResult();
                        _scanning = false;
                        _lastScanAt = _clock.ElapsedMilliseconds;
                        if (all != null) _all = all;
                    }

                    // None in use and no address set: the first one the scan found.
                    if (_configured.Length == 0 && _found == null)
                    {
                        if (_all.Length > 0) Update(_all[0].Host, _all[0]);
                        else wait = ScanRetryMs;
                    }
                }
                catch (Exception ex) { _scanning = false; _log("WledFinderError", ex.Message); wait = ScanRetryMs; }
                if (wait > 0) WaitHandle.WaitAny(new[] { _wake, _stop.Token.WaitHandle }, wait);
            }
        }

        private void Update(string host, Info info)
        {
            if (info != null)
            {
                _misses = 0;
                var before = _found;
                _found = info;
                if (before == null || before.Host != info.Host)
                    _log("WledFound", $"host={info.Host} name={info.Name} version={info.Version} leds={info.LedCount}");
                return;
            }
            // A configured host stays the target even while it doesn't answer: frames keep going.
            if (_configured.Length > 0 && host == _configured)
            {
                if (_found == null) _found = new Info { Host = host, Name = "", Version = "" };
                return;
            }
            if (_found != null && ++_misses >= MissesBeforeLost)
            {
                _log("WledLost", $"host={host}");
                _found = null;
                _misses = 0;
            }
        }

        // GET /json/info → its info, or null if it isn't a WLED controller or doesn't answer.
        private async Task<Info> Probe(string host)
        {
            try
            {
                using var res = await _http.GetAsync($"http://{host}/json/info", _stop.Token).ConfigureAwait(false);
                if (!res.IsSuccessStatusCode) return null;
                string body = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                return ParseInfo(host, body);
            }
            catch { return null; }
        }

        public static Info ParseInfo(string host, string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return null;
                if (!root.TryGetProperty("brand", out var brand) || brand.ValueKind != JsonValueKind.String || brand.GetString() != "WLED") return null;
                var info = new Info { Host = host, Name = Str(root, "name"), Version = Str(root, "ver"), Mac = Str(root, "mac") };
                if (root.TryGetProperty("leds", out var leds) && leds.ValueKind == JsonValueKind.Object
                    && leds.TryGetProperty("count", out var count) && count.TryGetInt32(out int n)) info.LedCount = n;
                if (root.TryGetProperty("wifi", out var wifi) && wifi.ValueKind == JsonValueKind.Object
                    && wifi.TryGetProperty("rssi", out var rssi) && rssi.TryGetInt32(out int r)) info.Rssi = r;
                return info;
            }
            catch (JsonException) { return null; }
        }

        private static string Str(JsonElement o, string key) =>
            o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : "";

        // Every other address of the TV's /24 subnets, probed ScanParallelism at a time: every
        // one that answers as WLED, lowest address first. null if the scan was cancelled.
        private async Task<Info[]> Scan()
        {
            var candidates = new List<string>();
            foreach (var own in LocalIPv4())
            {
                var b = own.GetAddressBytes();
                for (int i = 1; i < 255; i++)
                {
                    if (i == b[3]) continue;
                    string ip = $"{b[0]}.{b[1]}.{b[2]}.{i}";
                    if (!candidates.Contains(ip)) candidates.Add(ip);
                }
            }
            if (candidates.Count == 0) return Array.Empty<Info>();

            var found = new List<Info>();
            using var gate = new SemaphoreSlim(ScanParallelism);
            var tasks = candidates.Select(async ip =>
            {
                await gate.WaitAsync(_stop.Token).ConfigureAwait(false);
                try
                {
                    var info = await Probe(ip).ConfigureAwait(false);
                    if (info != null) lock (found) found.Add(info);
                }
                finally { gate.Release(); }
            }).ToArray();
            try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch (OperationCanceledException) { return null; }
            return found.OrderBy(i => IPAddress.Parse(i.Host).GetAddressBytes()[3]).ToArray();
        }

        private static IEnumerable<IPAddress> LocalIPv4()
        {
            NetworkInterface[] nics;
            try { nics = NetworkInterface.GetAllNetworkInterfaces(); } catch { yield break; }
            foreach (var nic in nics)
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                IPInterfaceProperties props;
                try { props = nic.GetIPProperties(); } catch { continue; }
                foreach (var a in props.UnicastAddresses)
                {
                    if (a.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(a.Address)) continue;
                    var bytes = a.Address.GetAddressBytes();
                    if (bytes[0] == 169 && bytes[1] == 254) continue;   // link-local
                    yield return a.Address;
                }
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _thread?.Join(2000);
            _http.Dispose();
        }
    }
}
