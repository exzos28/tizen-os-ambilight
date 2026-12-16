using System;
using System.Threading;
using static System.FormattableString;

namespace Service
{
    // One capture of the TV's video plane (SecVideoPlane on a TV, a fake in the tests).
    interface IVideoPlaneSource
    {
        // Captures a frame into Y / C. Returns the library's code (see VideoPlaneCapture) and the
        // geometry fields it filled in; on an error they are whatever it left there.
        int Capture(out int retW, out int retH, out int retYPitch, out int retCPitch);
        ReadOnlySpan<byte> Y { get; }
        ReadOnlySpan<byte> C { get; }
    }

    // The software capture of the video plane (secvideo_api_capture_video_main): samples the same
    // edge spots as the hardware capture (Capture.Run). CaptureSources runs it next to Capture.Run
    // (VideoPlaneSource), on its own CaptureLoop thread, with the same contract: true on a clean
    // stop (token cancelled), false on failure, every frame to onFrame and status. Its "no picture"
    // frames (black, one failed read) don't count as a picture for FrameArbiter.
    //
    // The library's codes:
    //   0    a frame;
    //   -1   no picture right now (a menu, the TV's own UI, short gaps during playback): normal;
    //   -4   protected video, which the TV keeps from apps;
    //   -95  the implementation library isn't loaded (SecVideoPlane.Load explains why);
    //   else an error, and so is a 0 with a frame size that can't be read (Nv12EdgeSampler.TryResolve;
    //   a 0×0 size after a known one is fine). MaxErrors in a row end the run as failed, and
    //   CaptureLoop retries.
    // Without a picture (-1, -4) the strip goes dark after BlankAfterMs.
    //
    // Tizen-independent, so it is unit-tested in CI.
    static class VideoPlaneCapture
    {
        public const int NoPicture = -1, Protected = -4, NotImplemented = -95;

        public sealed class Timing
        {
            public int FrameMs = 80;       // ~12 fps, faster than the hardware capture's ~7
            public int IdleMs = 300;       // poll while there is no picture
            public int BlankAfterMs = 700; // without a frame for this long the strip goes dark
            public int MaxErrors = 50;     // errors in a row that end the run
        }

        public static bool Run(IVideoPlaneSource source, int h, int v, Action<EdgeFrame> onFrame,
            Action<string, string> log, CaptureStatus status, CancellationToken token, Timing timing = null)
        {
            timing ??= new Timing();
            int lastW = 0, lastH = 0;
            int errors = 0, lastRc = 0;
            var colors = new byte[2 * (h + v) * 3];
            var black = new EdgeFrame(h, v, new byte[colors.Length]);
            EdgeFrame frame = null;
            long lastPictureTicks = Environment.TickCount64;
            long lastFrameStart = -1; // start of the previous call, when it gave a picture
            bool loggedFirst = false;

            while (!token.IsCancellationRequested)
            {
                long start = Environment.TickCount64;
                int rc = source.Capture(out int retW, out int retH, out int yPitch, out int cPitch);
                int callMs = (int)(Environment.TickCount64 - start);

                if (rc != lastRc)
                {
                    log("VideoPlaneRc", Invariant($"{lastRc} -> {rc} ({retW}x{retH} pitch {yPitch}/{cPitch}, {callMs} ms)"));
                    lastRc = rc;
                }

                if (rc == 0
                    && Nv12EdgeSampler.TryResolve(retW, retH, yPitch, cPitch, source.Y.Length, source.C.Length, ref lastW, ref lastH, out var g)
                    && Nv12EdgeSampler.Sample(source.Y, source.C, g, h, v, colors))
                {
                    errors = 0;
                    lastPictureTicks = Environment.TickCount64;
                    if (!loggedFirst)
                    {
                        log("VideoPlaneFrame", Invariant($"{g.W}x{g.H} pitch {g.YPitch}/{g.CPitch}, {callMs} ms"));
                        loggedFirst = true;
                    }
                    // A frame handed out is never changed (outputs and the status may keep it).
                    if (frame == null || !colors.AsSpan().SequenceEqual(frame.Rgb))
                        frame = new EdgeFrame(h, v, (byte[])colors.Clone());
                    // frameMs is the frame period (the launcher shows fps from it), not the call's
                    // 4–8 ms: the loop waits out FrameMs between calls.
                    int periodMs = lastFrameStart >= 0 ? (int)(start - lastFrameStart) : Math.Max(callMs, timing.FrameMs);
                    lastFrameStart = start;
                    status.Frame(frame, periodMs, 1, 0, 0);
                    onFrame(frame);
                    Wait(token, timing.FrameMs - callMs);
                    continue;
                }

                if (rc == NotImplemented)
                {
                    status.Failed(CaptureFailure.Library, "video capture is not available on this TV (secvideo_api_capture_video_main returned -95)");
                    return false;
                }

                lastFrameStart = -1; // a gap isn't a frame period
                if (rc == NoPicture || rc == Protected)
                {
                    errors = 0;
                }
                else if (++errors >= timing.MaxErrors)
                {
                    // rc 0 here: a frame whose size or pitch can't be read (retW × retH, pitches).
                    status.Failed(CaptureFailure.Hardware, rc == 0
                        ? Invariant($"video capture returns frames it can't read: {retW}x{retH}, pitch {yPitch}/{cPitch}")
                        : Invariant($"video capture failed {errors} times in a row (last code {rc})"));
                    return false;
                }

                if (Environment.TickCount64 - lastPictureTicks >= timing.BlankAfterMs)
                {
                    status.Frame(black, callMs, 1, 1, rc);
                    onFrame(black);
                    frame = black;
                }
                Wait(token, timing.IdleMs - callMs);
            }
            return true;
        }

        private static void Wait(CancellationToken token, int ms)
        {
            if (ms > 0) token.WaitHandle.WaitOne(ms);
        }
    }
}
