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

    // A native software capture (SecVideoPlane, SecScreenCapture): what GuardedSoftwareSource
    // needs besides IVideoPlaneSource.
    interface INativePlane : IVideoPlaneSource
    {
        long Calls { get; }      // capture calls that returned
        bool Violated { get; }   // it wrote into a guard band
    }

    // A software capture as a CaptureSources source (template method: the subclasses load their
    // native capture and name it). Loading happens on the first run; a load failure is final for
    // this process and reported on every run. Frames go through VideoPlaneCapture.Run, pictures
    // (the full frame, #74) to the sink.
    //
    // A CrashGuard covers loading and each run until SafeCalls calls have returned (then it is
    // cleared): armed before, disarmed when the step ends normally (a run stopped by pause or the
    // service's own stop included). If the service dies inside one CrashGuard.MaxStrikes times in
    // a row, or the library writes outside its buffers, the capture stays off until the next app
    // version.
    abstract class GuardedSoftwareSource : ICaptureSource
    {
        public const int SafeCalls = 250;   // 20–30 s of frames; a heap the library broke fails by then

        private readonly CrashGuard _guard;
        private readonly IPictureSink _pictures;
        protected readonly Action<string, string> Log;
        private INativePlane _plane;   // the capture thread only
        private CaptureFailure _failure;
        private string _error;
        private bool _safe;

        protected GuardedSoftwareSource(CrashGuard guard, IPictureSink pictures, Action<string, string> log)
        {
            _guard = guard;
            _pictures = pictures;
            Log = log;
        }

        public abstract string Name { get; }
        public abstract int StaleMs { get; }
        public bool AdaptiveStale => false;

        // "video capture", for the guard's message; the event its loading logs.
        protected abstract string Label { get; }
        protected abstract string LoadEvent { get; }
        protected virtual VideoPlaneCapture.Timing Timing => null;
        protected abstract INativePlane LoadNative(out CaptureFailure failure, out string error);

        public bool Run(Action<EdgeFrame> onFrame, CaptureStatus status, CancellationToken token)
        {
            status.Starting();
            if (_plane == null && _error == null) Load();
            if (_plane == null)
            {
                status.Failed(_failure, _error);
                return false;
            }

            if (!_safe) _guard.Arm();
            try
            {
                return VideoPlaneCapture.Run(_plane, Config.TargetCaptureW, Config.TargetCaptureH,
                    frame => { MarkSafe(); onFrame(frame); }, Log, status, token, Timing, _pictures);
            }
            finally
            {
                // Also when the run threw (CaptureLoop logs it and retries): only a process that
                // died inside the run may leave its strike.
                MarkSafe();
                if (_plane.Violated)
                {
                    // It wrote outside its buffers: never again, in this process or the next.
                    _guard.Violation();
                    _failure = CaptureFailure.Library;
                    _error = _plane.UnusableReason(VideoPlaneCapture.VideoOutsideBuffers);   // the screen's code is the same 2000
                    _plane = null;
                }
                else if (!_safe) _guard.Disarm();   // the run ended without taking the process down
            }
        }

        private void Load()
        {
            string blocked = _guard.Blocked();
            if (blocked != null)
            {
                _failure = CaptureFailure.Library;
                _error = $"{Label} is off until the next app version: {blocked}";
                Log(LoadEvent, _error);
                return;
            }
            _guard.Arm();
            try { _plane = LoadNative(out _failure, out _error); }
            finally { _guard.Disarm(); }   // loading returned: the library's constructors didn't take the process down
        }

        private void MarkSafe()
        {
            if (_safe || _plane == null || _plane.Calls < SafeCalls) return;
            _guard.Clear();
            _safe = true;
        }
    }

    // The video plane (SecVideoPlane, secvideo_api_capture_video_main).
    sealed class VideoPlaneSource : GuardedSoftwareSource
    {
        public const int FrameStaleMs = 1000;   // longer than the ~0.75 s gaps during playback

        private readonly string _stubDir;

        // stubDir: where the package keeps res/libtzcapturec.so (SecVideoPlane.Load).
        public VideoPlaneSource(string stubDir, CrashGuard guard, IPictureSink pictures, Action<string, string> log)
            : base(guard, pictures, log) => _stubDir = stubDir;

        public override string Name => CaptureSources.VideoPlane;
        public override int StaleMs => FrameStaleMs;
        protected override string Label => "video capture";
        protected override string LoadEvent => "VideoPlaneLoad";
        protected override INativePlane LoadNative(out CaptureFailure failure, out string error) =>
            SecVideoPlane.Load(_stubDir, Log, out failure, out error);
    }

    // The screen (SecScreenCapture, secvideo_api_capture_screen). Experimental: mapped and tested
    // on one AU9000 only (#55), so CaptureSources starts it only on a TV without the hardware
    // capture and the video plane (auto), or when forced ("screen").
    sealed class ScreenSource : GuardedSoftwareSource
    {
        public const int FrameStaleMs = 1000;   // a frame every 120 ms

        private static readonly VideoPlaneCapture.Timing ScreenTiming = new VideoPlaneCapture.Timing { FrameMs = 120 };

        public ScreenSource(CrashGuard guard, IPictureSink pictures, Action<string, string> log)
            : base(guard, pictures, log) { }

        public override string Name => CaptureSources.Screen;
        public override int StaleMs => FrameStaleMs;
        protected override string Label => "screen capture";
        protected override string LoadEvent => "ScreenLoad";
        protected override VideoPlaneCapture.Timing Timing => ScreenTiming;
        protected override INativePlane LoadNative(out CaptureFailure failure, out string error) =>
            SecScreenCapture.Load(Log, out failure, out error);
    }
}
