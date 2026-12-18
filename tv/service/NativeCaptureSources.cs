using System;
using System.Threading;

namespace Service
{
    // The hardware capture (Capture.Run, libvideoenhance.so) as a CaptureSources source.
    sealed class PpiSource : ICaptureSource
    {
        private readonly Action<string, string> _log;
        private readonly Func<int> _delayMs;

        // delayMs: the capture delay in use (set-capture), read before every frame.
        public PpiSource(Action<string, string> log, Func<int> delayMs)
        {
            _log = log;
            _delayMs = delayMs;
        }

        public string Name => CaptureSources.Ppi;
        public int StaleMs => 1500;      // a frame takes 150–300 ms, up to 1.5 s with a long delay and one slot
        public bool AdaptiveStale => true;

        public bool Run(Action<EdgeFrame> onFrame, CaptureStatus status, CancellationToken token) =>
            Capture.Run(onFrame, _log, status, _delayMs, token);
    }

    // The video plane (SecVideoPlane, VideoPlaneCapture) as a CaptureSources source. The libraries
    // are loaded on the first run; a load failure is final for this process and reported on every
    // run.
    sealed class VideoPlaneSource : ICaptureSource
    {
        private readonly string _stubDir;
        private readonly Action<string, string> _log;
        private SecVideoPlane _plane;   // the capture thread only
        private CaptureFailure _failure;
        private string _error;

        // stubDir: where the package keeps res/libtzcapturec.so (SecVideoPlane.Load).
        public VideoPlaneSource(string stubDir, Action<string, string> log)
        {
            _stubDir = stubDir;
            _log = log;
        }

        public string Name => CaptureSources.VideoPlane;
        public int StaleMs => 1000;      // longer than the ~0.75 s gaps during playback
        public bool AdaptiveStale => false;

        public bool Run(Action<EdgeFrame> onFrame, CaptureStatus status, CancellationToken token)
        {
            status.Starting();
            if (_plane == null && _error == null)
                _plane = SecVideoPlane.Load(_stubDir, _log, out _failure, out _error);
            if (_plane == null)
            {
                status.Failed(_failure, _error);
                return false;
            }
            return VideoPlaneCapture.Run(_plane, Config.TargetCaptureW, Config.TargetCaptureH, onFrame, _log, status, token);
        }
    }

    // The screen (SecScreenCapture, secvideo_api_capture_screen) as a CaptureSources source.
    // Experimental: mapped and tested on one AU9000 only (#55), so CaptureSources starts it only on
    // a TV without the hardware capture and the video plane (auto), or when forced ("screen"). A
    // CrashGuard covers loading and each run until SafeCalls calls have returned (then it is
    // cleared): armed before, disarmed when the step ends normally (a run stopped by pause or the
    // service's own stop included). If the service dies inside one CrashGuard.MaxStrikes times in
    // a row, or the library writes outside its buffers, the source stays off until the next app
    // version. A load failure
    // is final for this process, as for the video plane.
    sealed class ScreenSource : ICaptureSource
    {
        public const int SafeCalls = 250;   // ~30 s of frames; a heap the library broke fails by then

        private static readonly VideoPlaneCapture.Timing ScreenTiming = new VideoPlaneCapture.Timing { FrameMs = 120 };

        private readonly CrashGuard _guard;
        private readonly Action<string, string> _log;
        private SecScreenCapture _screen;   // the capture thread only
        private CaptureFailure _failure;
        private string _error;
        private bool _safe;

        public ScreenSource(CrashGuard guard, Action<string, string> log)
        {
            _guard = guard;
            _log = log;
        }

        public string Name => CaptureSources.Screen;
        public int StaleMs => 1000;      // a frame every 120 ms
        public bool AdaptiveStale => false;

        public bool Run(Action<EdgeFrame> onFrame, CaptureStatus status, CancellationToken token)
        {
            status.Starting();
            if (_screen == null && _error == null) Load();
            if (_screen == null)
            {
                status.Failed(_failure, _error);
                return false;
            }

            if (!_safe) _guard.Arm();
            bool clean = VideoPlaneCapture.Run(_screen, Config.TargetCaptureW, Config.TargetCaptureH,
                frame => { MarkSafe(); onFrame(frame); }, _log, status, token, ScreenTiming);
            MarkSafe();
            bool violation = !clean && status.Failure == CaptureFailure.Library;
            if (!_safe && !violation) _guard.Disarm();   // the run ended without taking the process down
            if (violation)
            {
                // It wrote outside its buffers: never again, in this process or the next.
                _guard.Violation();
                _failure = CaptureFailure.Library;
                _error = _screen.UnusableReason(SecScreenCapture.OutsideBuffers);
                _screen = null;
            }
            return clean;
        }

        private void Load()
        {
            string blocked = _guard.Blocked();
            if (blocked != null)
            {
                _failure = CaptureFailure.Library;
                _error = $"screen capture is off until the next app version: {blocked}";
                _log("ScreenLoad", _error);
                return;
            }
            _guard.Arm();
            _screen = SecScreenCapture.Load(_log, out _failure, out _error);
            _guard.Disarm();   // loading returned: the library's constructors didn't take the process down
        }

        private void MarkSafe()
        {
            if (_safe || _screen == null || _screen.Calls < SafeCalls) return;
            _guard.Clear();
            _safe = true;
        }
    }
}
