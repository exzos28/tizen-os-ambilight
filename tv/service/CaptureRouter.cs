using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace Service
{
    // Which capture to use (res/ambilight.json "captureBackend"; not in the launcher's settings).
    //   Auto        the hardware capture; the video plane only if this TV has no hardware capture;
    //   Ppi         the hardware capture only, as before the video plane existed;
    //   VideoPlane  the video plane only, to try it on a TV that has the hardware capture.
    enum CaptureBackend { Auto, Ppi, VideoPlane }

    // Picks the capture for each CaptureLoop run. In Auto the hardware capture (Capture.Run) runs
    // as it always did; only when it fails because the TV doesn't have it (Library / Symbols,
    // which a retry can't change) does this run, and every later one, use the video plane
    // instead. Other hardware failures (Hardware: not ready right after boot) are retried as before,
    // so a TV whose hardware capture works never loads the video-plane libraries.
    //
    // Tizen-independent (both captures are passed in), so it is unit-tested in CI.
    sealed class CaptureRouter
    {
        public const string Ppi = "ppi", VideoPlane = "videoPlane";

        private readonly CaptureLoop.RunCapture _ppi, _videoPlane;
        private readonly CaptureStatus _status;
        private readonly Action<string, string> _log;
        private readonly CaptureBackend _mode;
        private bool _noHardwareCapture;   // only touched on the capture thread

        public CaptureRouter(CaptureBackend mode, CaptureLoop.RunCapture ppi, CaptureLoop.RunCapture videoPlane,
            CaptureStatus status, Action<string, string> log)
        {
            _mode = mode;
            _ppi = ppi;
            _videoPlane = videoPlane;
            _status = status;
            _log = log;
        }

        public bool Run(CancellationToken token)
        {
            if (_mode == CaptureBackend.VideoPlane || (_mode == CaptureBackend.Auto && _noHardwareCapture))
                return RunVideoPlane(token);

            _status.Backend(Ppi);
            bool clean = _ppi(token);
            if (clean || _mode == CaptureBackend.Ppi || token.IsCancellationRequested) return clean;

            var failure = _status.Failure;
            if (failure != CaptureFailure.Library && failure != CaptureFailure.Symbols) return false;

            _noHardwareCapture = true;
            _log("CaptureBackend", $"no hardware capture ({failure.ToString().ToLowerInvariant()}): using the video plane");
            _status.ForgetFailure();
            return RunVideoPlane(token);
        }

        private bool RunVideoPlane(CancellationToken token)
        {
            _status.Backend(VideoPlane);
            return _videoPlane(token);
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
                    case Ppi: return CaptureBackend.Ppi;
                    case VideoPlane: return CaptureBackend.VideoPlane;
                }
                warnings.Add($@"captureBackend must be ""auto"", ""{Ppi}"" or ""{VideoPlane}"" — using auto");
                return CaptureBackend.Auto;
            }
            catch (JsonException)
            {
                return CaptureBackend.Auto;   // OutputConfig reports the broken file
            }
        }
    }
}
