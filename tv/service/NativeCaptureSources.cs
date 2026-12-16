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
}
